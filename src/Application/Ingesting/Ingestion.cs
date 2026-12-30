using Application.Abstractions;
using Application.Threading;
using Domain.Communications;
using Domain.Sources;
using Domain.Suppressions;
using Microsoft.Extensions.Logging;

namespace Application.Ingesting;

/// <summary>What one sync did. <see cref="Failure"/> is set when it stopped early; the windows before the one it
/// stopped in are kept, and that one is read again next time.</summary>
public sealed record SyncReport(string Source, int Seen, int Added, int Changed, DateTimeOffset? ReadThrough, string? Failure);

/// <summary>
/// Reads a provider's history into the ledger, a window at a time, from where the last read ended until the present.
/// One provider id is one communication, so reading a record twice changes nothing, and a text we sent ourselves is
/// found again here and only has its delivery brought up to date.
/// </summary>
public sealed class Ingestion(ILedger ledger, ISources sources, ISuppressions suppressions, ITextLog texts, ICallLog calls,
    IEnumerable<IMailbox> mailboxes, Domain.Senders.SenderBook senders, TimeProvider clock,
    ILogger<Ingestion> log)
{
    public Task<SyncReport> Texts(CancellationToken ct) =>
        Sync(Source.Texts, texts.Read, seen => seen.ProviderId, seen => seen.At,
            (id, seen) => Observed.StillSettling(seen, clock.GetUtcNow()) ? null : Observed.Text(id, seen), Observed.Text, ct);

    public Task<SyncReport> Calls(CancellationToken ct) =>
        Sync(Source.Calls, calls.Read, seen => seen.ProviderId, seen => seen.StartedAt,
            (id, seen) => Observed.Call(id, seen), Observed.Call, ct, Placed);

    /// <summary>The mailbox, inbox and sent. A message is never changed once held; the copy of an email this service
    /// sent is passed over, because that email is already held.</summary>
    public async Task<SyncReport> Mail(CancellationToken ct) => (await Mails(ct))[0];

    /// <summary>Every mailbox that is configured, one after the other; with none configured, the first, so its
    /// report says what is missing.</summary>
    public async Task<IReadOnlyList<SyncReport>> Mails(CancellationToken ct)
    {
        var configured = mailboxes.Where(m => m.Address is not null).ToList();
        if (configured.Count == 0) configured = [.. mailboxes.Take(1)];
        var reports = new List<SyncReport>();
        foreach (var mailbox in configured) reports.Add(await Mail(mailbox, ct));
        return reports;
    }

    private Task<SyncReport> Mail(IMailbox mailbox, CancellationToken ct)
    {
        var ours = new HashSet<string>(new[] { senders.Transactional?.Address, senders.Marketing?.Address }.Concat(mailboxes.Select(m => m.Address)).OfType<string>());
        return Sync(mailbox.Source, mailbox.Read, seen => seen.ProviderId, seen => seen.At,
            (id, seen) => Observed.Mail(id, seen, ours, mailbox.Provider), (_, _) => null, ct,
            async (seen, stop) =>
            {
                var mail = Observed.Mail(Guid.Empty, seen, ours, mailbox.Provider);
                if (mail.Direction != Direction.Outbound || mail.To.Length == 0) return false;
                var sent = await ledger.SentEmails(mail.To, mail.OccurredAt - Observed.CopyWithin, mail.OccurredAt + Observed.CopyWithin, stop);
                return sent.Any(email => Observed.IsCopyOf(email, mail));
            }, mailbox.Provider, countOurs: false);
    }

    /// <summary>The call we placed that this log record is, brought up to date; false when it is nobody's.</summary>
    private async Task<bool> Placed(CallSeen seen, CancellationToken ct)
    {
        if (seen.Direction != Direction.Outbound || Observed.Call(Guid.Empty, seen).To is not { Length: > 0 } to) return false;
        foreach (var placed in await ledger.PlacedCalls(to, seen.StartedAt - Observed.PlacedWithin, ct))
            if (Observed.IsPlaced(placed, seen) && await ledger.Swap(placed, Observed.Placed(placed, seen), ct)) return true;
        return false;
    }

    private async Task<SyncReport> Sync<TSeen>(string key, Func<Window, CancellationToken, IAsyncEnumerable<TSeen>> read,
        Func<TSeen, string> providerId, Func<TSeen, DateTimeOffset> at, Func<Guid, TSeen, Communication?> fresh,
        Func<Communication, TSeen, Communication?> changed, CancellationToken ct,
        Func<TSeen, CancellationToken, Task<bool>>? ours = null, string provider = Outbound.RingCentral, bool countOurs = true)
    {
        var source = await sources.Get(key, ct);
        var (seen, added, moved) = (0, 0, 0);
        while (true)
        {
            var now = clock.GetUtcNow();
            var window = source.Next(now);
            try
            {
                // Oldest first, whatever order the provider answers in: a STOP and the START after it must be
                // taken in the order they were sent.
                var read_ = new List<TSeen>();
                await foreach (var one in read(window, ct)) read_.Add(one);
                foreach (var one in read_.OrderBy(at))
                {
                    seen++;
                    var held = await ledger.FindByProvider(provider, providerId(one), ct);
                    if (held is null && ours is not null && await ours(one, ct)) moved += countOurs ? 1 : 0;
                    else if (held is null)
                    {
                        // The id is of the moment it happened, so ids sort as the history does.
                        // Null: too new to tell whose it is; the next read takes it.
                        if (fresh(Guid.CreateVersion7(at(one)), one) is { } communication && await ledger.Add(communication, ct))
                        {
                            added++;
                            await ledger.Thread(communication, ct);
                            // Only on first sight, so reading a STOP again never undoes a later lift.
                            if (SuppressionRules.OfReply(communication) is { } stop) await suppressions.Add(stop, ct);
                            else if (SuppressionRules.Lifts(communication)) await suppressions.Lift(communication.From, communication.OccurredAt, ct);
                        }
                    }
                    else if (changed(held, one) is { } now_ && await ledger.Swap(held, now_, ct)) moved++;
                }
            }
            catch (Exception failed) when (failed is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The window is not counted as read; the next sync starts it again.
                log.LogError("sync of {Source} stopped in {From:o}..{To:o}: {Failure}", key, window.From, window.To, failed.Message);
                source = source.Failed(failed.Message, clock.GetUtcNow());
                await sources.Save(source, CancellationToken.None);
                return new SyncReport(key, seen, added, moved, source.ReadThrough, failed.Message);
            }

            source = source.Read(window, clock.GetUtcNow());
            await sources.Save(source, ct);
            if (Source.CaughtUp(window, now)) break;
        }
        log.LogInformation("sync of {Source}: {Seen} seen, {Added} added, {Changed} changed, read through {ReadThrough:o}",
            key, seen, added, moved, source.ReadThrough);
        return new SyncReport(key, seen, added, moved, source.ReadThrough, null);
    }
}
