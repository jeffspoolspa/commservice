using System.Text.Json;
using System.Text.Json.Serialization;
using Application.Abstractions;
using Domain.Communications;
using Microsoft.EntityFrameworkCore;

namespace Ledger;

public sealed class PostgresDigests(IDbContextFactory<LedgerDb> dbs, TimeProvider? clock = null) : IDigests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    public async Task<IReadOnlyList<(Guid Communication, Direction Direction, string Transcript)>> Waiting(int limit, int tries, int version, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var rows = await db.Communications.AsNoTracking()
            .Where(c => c.Channel == Channel.Call
                && !db.Digests.Any(d => d.CommunicationId == c.Id && d.Version == version && (d.Digest != null || d.Attempts >= tries)))
            .Join(db.Transcripts.Where(t => t.Text != null), c => c.Id, t => t.CommunicationId, (c, t) => new { c.Id, c.Direction, c.OccurredAt, t.Text })
            .OrderByDescending(x => x.OccurredAt)
            .Take(limit)
            .ToListAsync(ct);
        return [.. rows.Select(r => (r.Id, r.Direction, r.Text!))];
    }

    public async Task<DigestHeld?> Find(Guid communication, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var row = await db.Digests.AsNoTracking().SingleOrDefaultAsync(d => d.CommunicationId == communication, ct);
        return row is null ? null : new(row.CommunicationId, row.Digest is null ? null : JsonSerializer.Deserialize<Digest>(row.Digest, Json),
            row.Model, row.Version, row.DigestedAt, row.Failure, row.Attempts);
    }

    public async Task Save(DigestHeld digest, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var row = await db.Digests.SingleOrDefaultAsync(d => d.CommunicationId == digest.Communication, ct);
        if (row is null) db.Digests.Add(row = new DigestRow { CommunicationId = digest.Communication });
        if (digest.Digest is not null)
            await PostgresNotices.OfCall(db, Domain.Notices.Notice.Digested, digest.Communication, (clock ?? TimeProvider.System).GetUtcNow(), ct);
        (row.Digest, row.Model, row.Version, row.DigestedAt, row.Failure, row.Attempts) =
            (digest.Digest is null ? null : JsonSerializer.Serialize(digest.Digest, Json), digest.Model, digest.Version, digest.At, digest.Failure, digest.Attempts);
        await db.SaveChangesAsync(ct);
    }
}
