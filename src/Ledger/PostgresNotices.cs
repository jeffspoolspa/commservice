using Application.Abstractions;
using Domain.Notices;
using Microsoft.EntityFrameworkCore;

namespace Ledger;

public sealed class PostgresNotices(IDbContextFactory<LedgerDb> dbs) : INotices, ISubscriptions
{
    /// <summary>Queues one notice for every subscription in force that wants this event. Called inside the write
    /// that makes the event true; the caller saves.</summary>
    internal static async Task Queue(LedgerDb db, string? type, Guid communication, DateTimeOffset at, CancellationToken ct)
    {
        if (type is null) return;
        var subscribers = await db.Subscriptions.AsNoTracking().Where(s => s.RemovedAt == null).Select(s => new { s.Id, s.Events }).ToListAsync(ct);
        foreach (var subscriber in subscribers.Where(s => s.Events.Length == 0 || s.Events.Contains(type)))
            db.Notices.Add(new NoticeRow { Id = Guid.CreateVersion7(at), SubscriptionId = subscriber.Id, Type = type, CommunicationId = communication, CreatedAt = at, NextAttemptAt = at });
    }

    /// <summary>The same for a call that gained its transcript or digest.</summary>
    internal static async Task OfCall(LedgerDb db, string type, Guid communication, DateTimeOffset at, CancellationToken ct)
    {
        var occurred = await db.Communications.Where(c => c.Id == communication).Select(c => (DateTimeOffset?)c.OccurredAt).SingleOrDefaultAsync(ct);
        if (occurred is not null) await Queue(db, Notice.OfCall(type, occurred.Value, at), communication, at, ct);
    }

    public async Task<IReadOnlyList<NoticeDue>> Due(int limit, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var rows = await db.Notices.AsNoTracking().Where(n => n.NextAttemptAt != null && n.NextAttemptAt <= now)
            .Join(db.Subscriptions.Where(s => s.RemovedAt == null), n => n.SubscriptionId, s => s.Id, (n, s) => new { n, s.Url, s.Secret })
            .OrderBy(x => x.n.CreatedAt).ThenBy(x => x.n.Id).Take(limit).ToListAsync(ct);
        return [.. rows.Select(x => new NoticeDue(x.n.Id, x.n.Type, x.n.CommunicationId, x.n.CreatedAt, x.n.Attempts, x.n.SubscriptionId, x.Url, x.Secret))];
    }

    public async Task Delivered(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        await db.Notices.Where(n => n.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(n => n.DeliveredAt, at).SetProperty(n => n.NextAttemptAt, (DateTimeOffset?)null)
            .SetProperty(n => n.Attempts, n => n.Attempts + 1).SetProperty(n => n.Failure, (string?)null), ct);
    }

    public async Task Failed(Guid id, int attempts, DateTimeOffset? next, string failure, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        await db.Notices.Where(n => n.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(n => n.Attempts, attempts).SetProperty(n => n.NextAttemptAt, next).SetProperty(n => n.Failure, failure), ct);
    }

    public async Task Add(Subscription subscription, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        db.Subscriptions.Add(new SubscriptionRow
        {
            Id = subscription.Id, Caller = subscription.Caller, Url = subscription.Url, Events = [.. subscription.Events],
            Secret = subscription.Secret, CreatedAt = subscription.CreatedAt,
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Subscription>> Of(string caller, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var rows = await db.Subscriptions.AsNoTracking().Where(s => s.Caller == caller && s.RemovedAt == null).OrderBy(s => s.CreatedAt).ToListAsync(ct);
        return [.. rows.Select(s => new Subscription(s.Id, s.Caller, s.Url, s.Events, s.Secret, s.CreatedAt))];
    }

    public async Task<bool> Remove(string caller, Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        return await db.Subscriptions.Where(s => s.Id == id && s.Caller == caller && s.RemovedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RemovedAt, at), ct) == 1;
    }
}
