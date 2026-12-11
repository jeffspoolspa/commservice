using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Microsoft.EntityFrameworkCore;

namespace Ledger;

public sealed class PostgresTranscripts(IDbContextFactory<LedgerDb> dbs, TimeProvider? clock = null) : ITranscripts
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<(Guid Communication, string RecordingId)>> Waiting(int limit, int tries, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var rows = await db.Communications.AsNoTracking()
            .Where(c => c.Channel == Channel.Call && c.RecordingId != null
                && !db.Transcripts.Any(t => t.CommunicationId == c.Id && (t.Text != null || t.Attempts >= tries)))
            .OrderByDescending(c => c.OccurredAt)
            .Take(limit)
            .Select(c => new { c.Id, c.RecordingId })
            .ToListAsync(ct);
        return [.. rows.Select(r => (r.Id, r.RecordingId!))];
    }

    public async Task<TranscriptHeld?> Find(Guid communication, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var row = await db.Transcripts.AsNoTracking().SingleOrDefaultAsync(t => t.CommunicationId == communication, ct);
        return row is null ? null : new(row.CommunicationId, row.Text, row.Model, row.TranscribedAt, row.Failure, row.Attempts,
            row.Turns is null ? null : JsonSerializer.Deserialize<List<Turn>>(row.Turns, Json));
    }

    public async Task Save(TranscriptHeld transcript, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var row = await db.Transcripts.SingleOrDefaultAsync(t => t.CommunicationId == transcript.Communication, ct);
        if (row is null) db.Transcripts.Add(row = new TranscriptRow { CommunicationId = transcript.Communication });
        if (row.Text is null && transcript.Text is not null)
            await PostgresNotices.OfCall(db, Domain.Notices.Notice.Transcribed, transcript.Communication, (clock ?? TimeProvider.System).GetUtcNow(), ct);
        (row.Text, row.Model, row.TranscribedAt, row.Failure, row.Attempts) =
            (transcript.Text, transcript.Model, transcript.At, transcript.Failure, transcript.Attempts);
        row.Turns = transcript.Turns is null ? null : JsonSerializer.Serialize(transcript.Turns, Json);
        await db.SaveChangesAsync(ct);
    }
}
