using Application.Abstractions;
using Domain.Suppressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger;

public sealed class PostgresSuppressions(IDbContextFactory<LedgerDb> dbs) : ISuppressions
{
    public async Task<IReadOnlyList<Suppression>> Active(string contactPoint, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var rows = await db.Suppressions.AsNoTracking()
            .Where(s => s.ContactPoint == contactPoint && s.LiftedAt == null).OrderBy(s => s.Id).ToListAsync(ct);
        return [.. rows.Select(r => new Suppression(r.ContactPoint, r.Scope, r.Cause, r.CreatedAt, r.CommunicationId, r.Note))];
    }

    public async Task<bool> Add(Suppression suppression, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        db.Suppressions.Add(new SuppressionRow
        {
            ContactPoint = suppression.ContactPoint, Scope = suppression.Scope, Cause = suppression.Cause,
            CommunicationId = suppression.Communication, Note = suppression.Note, CreatedAt = suppression.At.ToUniversalTime(),
        });
        try { await db.SaveChangesAsync(ct); return true; }
        // The (contact point, scope) index is the guard: one in force at a time.
        catch (DbUpdateException taken) when (taken.InnerException is PostgresException { SqlState: "23505" }) { return false; }
    }

    public async Task<int> Lift(string contactPoint, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var lifted = at.ToUniversalTime();
        return await db.Suppressions.Where(s => s.ContactPoint == contactPoint && s.LiftedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LiftedAt, lifted), ct);
    }
}
