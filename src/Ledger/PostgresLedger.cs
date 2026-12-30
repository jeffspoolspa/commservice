using System.Globalization;
using Application.Abstractions;
using Domain.Communications;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger;

public sealed class PostgresLedger(IDbContextFactory<LedgerDb> dbs, TimeProvider? clock = null) : ILedger
{
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task<Communication?> Begin(Communication communication, CancellationToken ct)
    {
        await using (var db = await dbs.CreateDbContextAsync(ct))
        {
            // The communication and what it is about land together or not at all.
            db.Communications.Add(Rows.Of(communication));
            try { await db.SaveChangesAsync(ct); return null; }
            // The (caller, key) index is the guard: a repeat or a concurrent twin lands here.
            catch (DbUpdateException taken) when (taken.InnerException is PostgresException { SqlState: "23505" }) { }
        }

        await using var again = await dbs.CreateDbContextAsync(ct);
        var held = await again.Communications.AsNoTracking().Include(c => c.References).SingleAsync(
            c => c.Caller == communication.Origin!.Caller && c.IdempotencyKey == communication.Origin.Key, ct);
        return Rows.ToDomain(held);
    }

    public async Task<bool> Add(Communication seen, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        db.Communications.Add(Rows.Of(seen));
        // The notice is queued in the same write: it is owed exactly when the communication is held.
        var now = Now;
        await PostgresNotices.Queue(db, Domain.Notices.Notice.Of(null, seen, now), seen.Id, now, ct);
        try { await db.SaveChangesAsync(ct); return true; }
        // The (provider, provider id) index is the guard: the same fact seen twice is one communication.
        catch (DbUpdateException taken) when (taken.InnerException is PostgresException { SqlState: "23505" }) { return false; }
    }

    public async Task<Communication?> FindByProvider(string provider, string providerId, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var row = await db.Communications.AsNoTracking().Include(c => c.References)
            .SingleOrDefaultAsync(c => c.Provider == provider && c.ProviderId == providerId, ct);
        return row is null ? null : Rows.ToDomain(row);
    }

    public async Task<bool> Swap(Communication was, Communication now, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        // Timestamps are kept to the microsecond; compare at that grain.
        var attempted = Rows.Micros(was.AttemptedAt);
        var (code, detail, attemptedNow) = (now.Failure?.Code, now.Failure?.Detail, Rows.Micros(now.AttemptedAt));
        var call = now.Content as CallContent;
        var messageId = (now.Content as EmailContent)?.Thread?.MessageId;
        var (duration, result, recording, progress) = (call?.DurationSeconds, call?.Result, call?.RecordingId, call?.Progress);
        // The move and its notice land together. The database is set to retry what a dropped connection breaks,
        // and a retried piece of work must hold its whole transaction, so it runs through that strategy.
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
        db.ChangeTracker.Clear();
        await using var both = await db.Database.BeginTransactionAsync(ct);
        var moved = await db.Communications
            .Where(c => c.Id == was.Id && c.Status == was.Status && c.AttemptedAt == attempted)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, now.Status)
                .SetProperty(c => c.ProviderId, now.ProviderId)
                .SetProperty(c => c.FailureCode, code)
                .SetProperty(c => c.ProviderDetail, detail)
                .SetProperty(c => c.AttemptedAt, attemptedNow)
                .SetProperty(c => c.DurationSeconds, duration)
                .SetProperty(c => c.CallResult, result)
                .SetProperty(c => c.RecordingId, recording)
                .SetProperty(c => c.CallProgress, progress)
                // Once learnt it stays: the mover may have read the email before it was.
                .SetProperty(c => c.MessageId, c => c.MessageId ?? messageId)
                .SetProperty(c => c.SentAt, now.SentAt)
                .SetProperty(c => c.DeliveredAt, now.DeliveredAt), ct);
        if (moved == 1)
        {
            var at = Now;
            await PostgresNotices.Queue(db, Domain.Notices.Notice.Of(was, now, at), now.Id, at, ct);
            await db.SaveChangesAsync(ct);
        }
        await both.CommitAsync(ct);
        return moved == 1;
        });
    }

    public async Task<IReadOnlyList<Communication>> PlacedCalls(string to, DateTimeOffset since, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var from = since.ToUniversalTime();
        var rows = await db.Communications.AsNoTracking().Include(c => c.References)
            .Where(c => c.Channel == Channel.Call && c.Direction == Direction.Outbound && c.Status == Status.Sent &&
                        c.Caller != null && c.ToAddress == to && c.OccurredAt >= from)
            .OrderBy(c => c.OccurredAt).ThenBy(c => c.Seq).ToListAsync(ct);
        return [.. rows.Select(Rows.ToDomain)];
    }

    public async Task<IReadOnlyList<Communication>> CallsUnderWay(DateTimeOffset since, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var from = since.ToUniversalTime();
        var rows = await db.Communications.AsNoTracking().Include(c => c.References)
            .Where(c => c.Channel == Channel.Call && c.Direction == Direction.Outbound && c.Status == Status.Sent &&
                        c.Caller != null && c.ProviderId != null && c.OccurredAt >= from &&
                        (c.CallProgress == null || c.CallProgress != CallProgress.Ended))
            .OrderBy(c => c.OccurredAt).ThenBy(c => c.Seq).ToListAsync(ct);
        return [.. rows.Select(Rows.ToDomain)];
    }

    public async Task<IReadOnlyList<Communication>> SentEmails(string to, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var (start, end) = (from.ToUniversalTime(), until.ToUniversalTime());
        var rows = await db.Communications.AsNoTracking().Include(c => c.References)
            .Where(c => c.Channel == Channel.Email && c.Direction == Direction.Outbound && c.Caller != null &&
                        c.ToAddress == to && c.OccurredAt >= start && c.OccurredAt <= end)
            .OrderBy(c => c.OccurredAt).ToListAsync(ct);
        return [.. rows.Select(Rows.ToDomain)];
    }

    public async Task<IReadOnlyList<Guid>> ThreadsWith(MailThread mail, CancellationToken ct)
    {
        string[] ids = [.. mail.Named];
        await using var db = await dbs.CreateDbContextAsync(ct);
        return await db.Communications.AsNoTracking()
            .Where(c => c.ThreadId != null && (ids.Contains(c.MessageId!) || c.Answers!.Any(a => ids.Contains(a))))
            .Select(c => c.ThreadId!.Value).Distinct().ToListAsync(ct);
    }

    public async Task Join(Guid thread, IReadOnlyList<Guid> others, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        await db.Communications.Where(c => c.ThreadId != null && others.Contains(c.ThreadId.Value))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ThreadId, thread), ct);
    }

    public async Task<Communication?> Find(Guid id, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var row = await db.Communications.AsNoTracking().Include(c => c.References).SingleOrDefaultAsync(c => c.Id == id, ct);
        return row is null ? null : Rows.ToDomain(row);
    }

    public async Task<CommunicationPage> Search(CommunicationQuery query, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var rows = db.Communications.AsNoTracking().Include(c => c.References).AsSplitQuery().AsQueryable();

        if (query.ContactPoint is { } point) rows = rows.Where(c => c.ToAddress == point || c.FromAddress == point);
        if (query.Reference is { } reference)
            rows = rows.Where(c => c.References.Any(r => r.Kind == reference.Kind && r.RefId == reference.Id));
        if (query.Thread is { } thread) rows = rows.Where(c => c.ThreadId == thread);
        if (query.Channel is { } channel) rows = rows.Where(c => c.Channel == channel);
        if (query.Direction is { } direction) rows = rows.Where(c => c.Direction == direction);
        if (query.Since is { } since) rows = rows.Where(c => c.OccurredAt >= since);
        if (query.Until is { } until) rows = rows.Where(c => c.OccurredAt < until);
        if (Cursor(query.Cursor) is var (at, seq))
            rows = rows.Where(c => c.OccurredAt < at || (c.OccurredAt == at && c.Seq < seq));

        var page = await rows.OrderByDescending(c => c.OccurredAt).ThenByDescending(c => c.Seq)
            .Take(query.Limit + 1).ToListAsync(ct);
        var more = page.Count > query.Limit;
        if (more) page.RemoveAt(page.Count - 1);
        var next = more ? string.Create(CultureInfo.InvariantCulture, $"{page[^1].OccurredAt.UtcTicks}_{page[^1].Seq}") : null;
        return new CommunicationPage([.. page.Select(Rows.ToDomain)], next);
    }

    /// <summary>A cursor is ours alone; one we did not make starts from the top.</summary>
    private static (DateTimeOffset At, long Seq)? Cursor(string? cursor)
    {
        if (cursor?.Split('_') is not [var ticks, var seq]) return null;
        return long.TryParse(ticks, CultureInfo.InvariantCulture, out var t) && t is > 0 and < 3155378975999999999 &&
               long.TryParse(seq, CultureInfo.InvariantCulture, out var s)
            ? (new DateTimeOffset(t, TimeSpan.Zero), s)
            : null;
    }
}

internal static class Rows
{
    internal static DateTimeOffset Micros(DateTimeOffset at) => new(at.UtcTicks - at.UtcTicks % 10, TimeSpan.Zero);

    internal static CommunicationRow Of(Communication c)
    {
        var email = c.Content as EmailContent;
        var call = c.Content as CallContent;
        return new CommunicationRow
        {
            Id = c.Id, Channel = c.Channel, Direction = c.Direction, Purpose = c.Purpose, Status = c.Status,
            FromAddress = c.From, ToAddress = c.To, FromName = email?.FromName, ReplyTo = email?.ReplyTo,
            Subject = email?.Subject, BodyHtml = email?.Html,
            BodyText = email is not null ? email.Text : (c.Content as TextContent)?.Body,
            Cc = [.. email?.Cc ?? []], Bcc = [.. email?.Bcc ?? []],
            MessageId = email?.Thread?.MessageId, Answers = email?.Thread is { Answers.Count: > 0 } thread ? [.. thread.Answers] : null,
            ThreadId = c.ThreadId,
            Provider = c.Provider, ProviderId = c.ProviderId, FailureCode = c.Failure?.Code,
            ProviderDetail = c.Failure?.Detail, Caller = c.Origin?.Caller, IdempotencyKey = c.Origin?.Key,
            BodyHash = c.Origin?.BodyHash, Actor = c.Origin?.Actor, Reason = c.Origin?.Reason,
            DurationSeconds = call?.DurationSeconds, CallResult = call?.Result, RecordingId = call?.RecordingId, RingFirst = call?.Ring, CallProgress = call?.Progress,
            OccurredAt = Micros(c.OccurredAt), AttemptedAt = Micros(c.AttemptedAt),
            SentAt = c.SentAt, DeliveredAt = c.DeliveredAt,
            References = [.. c.References.Select(r => new ReferenceRow { CommunicationId = c.Id, Kind = r.Kind, RefId = r.Id })],
        };
    }

    internal static Communication ToDomain(CommunicationRow row) => new()
    {
        Id = row.Id, ThreadId = row.ThreadId, Channel = row.Channel, Direction = row.Direction, Purpose = row.Purpose,
        From = row.FromAddress, To = row.ToAddress,
        Content = row.Channel switch
        {
            Channel.Email => new EmailContent(row.Subject ?? "", row.BodyHtml ?? "", row.BodyText, row.Cc, row.Bcc, row.ReplyTo, row.FromName,
                row.MessageId is null && row.Answers is null ? null : new MailThread(row.MessageId, row.Answers ?? [])),
            Channel.Call => new CallContent(row.DurationSeconds ?? 0, row.CallResult, row.RecordingId, row.RingFirst, row.CallProgress),
            _ => new TextContent(row.BodyText ?? ""),
        },
        Status = row.Status, Provider = row.Provider, ProviderId = row.ProviderId,
        Failure = row.FailureCode is null ? null : new Failure(row.FailureCode, row.ProviderDetail),
        Origin = row.Caller is null ? null
            : new Origin(row.Caller, row.IdempotencyKey ?? "", row.BodyHash ?? "", row.Actor ?? row.Caller, row.Reason),
        References = [.. row.References.OrderBy(r => r.Kind).ThenBy(r => r.RefId).Select(r => Reference.Of(r.Kind, r.RefId).Value)],
        OccurredAt = row.OccurredAt, AttemptedAt = row.AttemptedAt, SentAt = row.SentAt, DeliveredAt = row.DeliveredAt,
    };
}
