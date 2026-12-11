using Application.Abstractions;
using Domain.Communications;

namespace Application.Digesting;

/// <summary>How one round of digesting went.</summary>
public sealed record DigestRound(int Digested, int Failed, string? Stopped);

/// <summary>Has the transcripts of calls read, a few at a time, newest first: what each call was about, who spoke,
/// what is owed after it. A transcript that cannot be read is tried <see cref="Digest.Tries"/> times and then left;
/// a reason that is not the transcript's own stops the round and costs no try. Asking for a new version reads
/// every call again.</summary>
public sealed class CallDigesting(IDigests digests, IDigester digester, TimeProvider clock)
{
    public async Task<DigestRound> Run(int limit, int version, CancellationToken ct, int together = 1)
    {
        var waiting = await digests.Waiting(limit, Digest.Tries, version, ct);
        var (done, failed, next) = (0, 0, -1);
        string? stopped = null;

        async Task Worker()
        {
            while (Volatile.Read(ref stopped) is null && Interlocked.Increment(ref next) is var mine && mine < waiting.Count)
            {
                var (made, standing) = await One(waiting[mine].Communication, waiting[mine].Direction, waiting[mine].Transcript, version, ct);
                if (standing is not null) Interlocked.CompareExchange(ref stopped, standing, null);
                else if (made) Interlocked.Increment(ref done);
                else Interlocked.Increment(ref failed);
            }
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Clamp(together, 1, 16)).Select(_ => Worker()));
        return new(done, failed, stopped);
    }

    private async Task<(bool Made, string? Standing)> One(Guid id, Direction direction, string transcript, int version, CancellationToken ct)
    {
        // A digest of another version is not counted against this one.
        var held = await digests.Find(id, ct) is { } found && found.Version == version ? found : new DigestHeld(id, null, null, version, null, null, 0);

        Digested digested;
        try { digested = await digester.Digest(direction, transcript, ct); }
        catch (HttpRequestException) { return (false, "the reader could not be reached"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { digested = Digested.Refused("reader_timed_out"); }
        if (digested.Standing) return (false, digested.Failure);

        if (digested.Digest is not null)
        {
            await digests.Save(held with { Digest = digested.Digest, Model = digested.Model, At = clock.GetUtcNow(), Failure = null, Attempts = held.Attempts + 1 }, ct);
            return (true, null);
        }
        await digests.Save(held with { Failure = digested.Failure, Attempts = held.Attempts + 1 }, ct);
        return (false, null);
    }
}
