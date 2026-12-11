using Application.Abstractions;
using Domain.Communications;

namespace Application.Transcribing;

/// <summary>How one round of transcribing went.</summary>
public sealed record TranscriptionRound(int Transcribed, int Failed, string? Stopped);

/// <summary>Turns the recordings of calls into text, a few at a time, newest first. A recording that cannot be
/// transcribed is tried <see cref="Transcript.Tries"/> times and then left; a reason that is not the recording's
/// own stops the round and costs no try.</summary>
public sealed class Transcription(ITranscripts transcripts, ICallRecordings recordings, ITranscriber transcriber, TimeProvider clock)
{
    /// <summary>One round: up to <paramref name="limit"/> waiting recordings, <paramref name="together"/> at a time.</summary>
    public async Task<TranscriptionRound> Run(int limit, CancellationToken ct, int together = 1)
    {
        var waiting = await transcripts.Waiting(limit, Transcript.Tries, ct);
        var (done, failed, next) = (0, 0, -1);
        string? stopped = null;

        async Task Worker()
        {
            while (Volatile.Read(ref stopped) is null && Interlocked.Increment(ref next) is var mine && mine < waiting.Count)
            {
                var (text, standing) = await One(waiting[mine].Communication, waiting[mine].RecordingId, ct);
                if (standing is not null) Interlocked.CompareExchange(ref stopped, standing, null);
                else if (text) Interlocked.Increment(ref done);
                else Interlocked.Increment(ref failed);
            }
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Clamp(together, 1, 16)).Select(_ => Worker()));
        return new(done, failed, stopped);
    }

    /// <summary>One recording. True when it now has a transcript, false when it was tried and has none; a reason
    /// when the round should stop, and nothing was held against the recording.</summary>
    private async Task<(bool Transcribed, string? Standing)> One(Guid id, string recordingId, CancellationToken ct)
    {
        var held = await transcripts.Find(id, ct) ?? new TranscriptHeld(id, null, null, null, null, 0);

        byte[]? recording;
        try { recording = await recordings.Fetch(recordingId, ct); }
        catch (InvalidOperationException refused) { return (false, refused.Message); }
        catch (HttpRequestException) { return (false, "the carrier could not be reached"); }

        Heard heard;
        if (recording is null) heard = Heard.Refused("recording_gone");
        else if (recording.Length == 0) heard = Heard.Refused("recording_empty");
        else if (recording.Length > Transcript.LargestRecordingBytes) heard = Heard.Refused("recording_too_large");
        else
        {
            try { heard = await transcriber.Hear(recording, ct); }
            catch (HttpRequestException) { return (false, "the transcriber could not be reached"); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { heard = Heard.Refused("transcriber_timed_out"); }
        }
        if (heard.Standing) return (false, heard.Failure);

        if (heard.Text is not null)
        {
            await transcripts.Save(held with { Text = heard.Text, Model = heard.Model, At = clock.GetUtcNow(), Failure = null, Attempts = held.Attempts + 1, Turns = heard.Turns }, ct);
            return (true, null);
        }
        // A recording that is gone or too large will not change: it is not tried again.
        var final = heard.Failure is "recording_gone" or "recording_too_large" or "recording_empty";
        await transcripts.Save(held with { Failure = heard.Failure, Attempts = final ? Transcript.Tries : held.Attempts + 1 }, ct);
        return (false, null);
    }
}
