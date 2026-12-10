using Application.Abstractions;
using Domain.Sources;
using Microsoft.EntityFrameworkCore;

namespace Ledger;

public sealed class PostgresSources(IDbContextFactory<LedgerDb> dbs) : ISources
{
    public async Task<Source> Get(string key, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var row = await db.Sources.AsNoTracking().SingleOrDefaultAsync(s => s.Key == key, ct);
        return row is null ? Source.New(key)
            : Source.New(key) with { ReadThrough = row.ReadThrough, LastRunAt = row.LastRunAt, LastFailure = row.LastFailure };
    }

    public async Task Save(Source source, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var row = await db.Sources.SingleOrDefaultAsync(s => s.Key == source.Key, ct);
        if (row is null) db.Sources.Add(row = new SourceRow { Key = source.Key });
        (row.ReadThrough, row.LastRunAt, row.LastFailure) = (source.ReadThrough, source.LastRunAt, source.LastFailure);
        await db.SaveChangesAsync(ct);
    }
}
