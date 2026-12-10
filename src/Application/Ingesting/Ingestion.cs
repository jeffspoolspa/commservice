using Application.Abstractions;
using Domain.Communications;
using Domain.Sources;
using Microsoft.Extensions.Logging;

namespace Application.Ingesting;

/// <summary>What one sync did. <see cref="Failure"/> is set when it stopped early; what it had read is kept, and the
/// window it stopped in is read again next time.</summary>
public sealed record SyncReport(string Source, int Seen, int Added, int Changed, DateTimeOffset? ReadThrough, string? Failure);

/// <summary>
/// Reads a provider's history into the ledger, a window at a time, from where the last read ended until the present.
/// One provider id is one communication, so reading a record twice changes nothing, and a text we sent ourselves is
/// found again here and only has its delivery brought up to date.
/// </summary>
public sealed class Ingestion(ILedger ledger, ISources sources, ITextLog texts, ICallLog calls, TimeProvider clock,
    ILogger<Ingestion> log)
{
    public Task<SyncReport> Texts(CancellationToken ct) =>
        Sync(Source.Texts, texts.Read, seen => seen.ProviderId, seen => seen.At,
            (id, seen) => Observed.StillSettling(seen, clock.GetUtcNow()) ? null : Observed.Text(id, seen), Observed.Text, ct);

    public Task<SyncReport> Calls(CancellationToken ct) =>
        Sync(Source.Calls, calls.Read, seen => seen.ProviderId, seen => seen.StartedAt,
            (id, seen) => Observed.Call(id, seen), Observed.Call, ct);

    private async Task<SyncReport> Sync<TSeen>(string key, Func<Window, CancellationToken, IAsyncEnumerable<TSeen>> read,
        Func<TSeen, string> providerId, Func<TSeen, DateTimeOffset> at, Func<Guid, TSeen, Communication?> fresh,
        Func<Communication, TSeen, Communication?> changed, CancellationToken ct)
    {
        var source = await sources.Get(key, ct);
        var (seen, added, moved) = (0, 0, 0);
        while (true)
        {
            var now = clock.GetUtcNow();
            var window = source.Next(now);
            try
            {
                await foreach (var one in read(window, ct))
                {
                    seen++;
                    var held = await ledger.FindByProvider(Outbound.RingCentral, providerId(one), ct);
                    if (held is null)
                    {
                        // The id is of the moment it happened, so ids sort as the history does.
                        // Null: too new to tell whose it is; the next read takes it.
                        if (fresh(Guid.CreateVersion7(at(one)), one) is { } communication && await ledger.Add(communication, ct)) added++;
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
