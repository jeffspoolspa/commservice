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
    public async Task<TranscriptionRound> Run(int limit, CancellationToken ct)
    {
        var (done, failed) = (0, 0);
        foreach (var (id, recordingId) in await transcripts.Waiting(limit, Transcript.Tries, ct))
        {
            var held = await transcripts.Find(id, ct) ?? new TranscriptHeld(id, null, null, null, null, 0);

            byte[]? recording;
            try { recording = await recordings.Fetch(recordingId, ct); }
            catch (InvalidOperationException refused) { return new(done, failed, refused.Message); }
            catch (HttpRequestException) { return new(done, failed, "the carrier could not be reached"); }

            Heard heard;
            if (recording is null) heard = Heard.Refused("recording_gone");
            else if (recording.Length == 0) heard = Heard.Refused("recording_empty");
            else if (recording.Length > Transcript.LargestRecordingBytes) heard = Heard.Refused("recording_too_large");
            else
            {
                try { heard = await transcriber.Hear(recording, ct); }
                catch (HttpRequestException) { return new(done, failed, "the transcriber could not be reached"); }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested) { heard = Heard.Refused("transcriber_timed_out"); }
            }
            if (heard.Standing) return new(done, failed, heard.Failure);

            if (heard.Text is not null)
            {
                await transcripts.Save(held with { Text = heard.Text, Model = heard.Model, At = clock.GetUtcNow(), Failure = null, Attempts = held.Attempts + 1 }, ct);
                done++;
            }
            else
            {
                // A recording that is gone or too large will not change: it is not tried again.
                var final = heard.Failure is "recording_gone" or "recording_too_large" or "recording_empty";
                await transcripts.Save(held with { Failure = heard.Failure, Attempts = final ? Transcript.Tries : held.Attempts + 1 }, ct);
                failed++;
            }
        }
        return new(done, failed, null);
    }
}
