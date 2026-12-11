using Application.Transcribing;
using Microsoft.Extensions.Options;

namespace Service.Workers;

public sealed class TranscriptionSettings
{
    public const string Section = "Transcription";

    /// <summary>Off unless turned on: it needs the transcriber's key, and every recording goes to the transcriber.</summary>
    public bool Enabled { get; set; }

    /// <summary>How many recordings one round takes. The carrier allows few recording downloads a minute.</summary>
    public int PerRound { get; set; } = 8;

    /// <summary>How many recordings are worked on at once.</summary>
    public int Together { get; set; } = 4;

    public int EveryMinutes { get; set; } = 1;
}

/// <summary>Transcribes the recordings of calls, a few each round, newest first, until none wait.</summary>
public sealed class TranscriptionWorker(Transcription transcription, IOptions<TranscriptionSettings> settings, TimeProvider clock,
    ILogger<TranscriptionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!settings.Value.Enabled)
        {
            log.LogInformation("transcription is off (Transcription:Enabled)");
            return;
        }
        var every = TimeSpan.FromMinutes(Math.Max(1, settings.Value.EveryMinutes));
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var perRound = Math.Clamp(settings.Value.PerRound, 1, 50);
                var round = await transcription.Run(perRound, stopping, settings.Value.Together);
                if (round.Transcribed + round.Failed > 0 || round.Stopped is not null)
                    log.LogInformation("transcription: {Transcribed} transcribed, {Failed} not{Stopped}", round.Transcribed, round.Failed,
                        round.Stopped is null ? "" : $"; stopped: {round.Stopped}");
                // A full round that went through means more are waiting: carry on without the pause.
                if (round.Stopped is null && round.Transcribed + round.Failed >= perRound && round.Transcribed > 0) continue;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception failed) { log.LogError("transcription round failed: {Failure}", failed.GetType().Name); }

            try { await Task.Delay(every, clock, stopping); }
            catch (OperationCanceledException) { return; }
        }
    }
}
