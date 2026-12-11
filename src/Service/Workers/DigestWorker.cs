using Application.Digesting;
using Microsoft.Extensions.Options;

namespace Service.Workers;

public sealed class DigestSettings
{
    public const string Section = "Digest";

    /// <summary>Off unless turned on: it needs the reader's key, and every transcript goes to the reader.</summary>
    public bool Enabled { get; set; }

    /// <summary>Which reading is wanted. Raise it after changing what the reader is asked (the topics, the model)
    /// and every call is read again.</summary>
    public int Version { get; set; } = 1;

    public int PerRound { get; set; } = 20;

    /// <summary>How many transcripts are read at once.</summary>
    public int Together { get; set; } = 4;

    public int EveryMinutes { get; set; } = 1;
}

/// <summary>Has the transcripts of calls read, a few each round, newest first, until none wait.</summary>
public sealed class DigestWorker(CallDigesting digesting, IOptions<DigestSettings> settings, TimeProvider clock, ILogger<DigestWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!settings.Value.Enabled)
        {
            log.LogInformation("digesting is off (Digest:Enabled)");
            return;
        }
        var every = TimeSpan.FromMinutes(Math.Max(1, settings.Value.EveryMinutes));
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var perRound = Math.Clamp(settings.Value.PerRound, 1, 100);
                var round = await digesting.Run(perRound, settings.Value.Version, stopping, settings.Value.Together);
                if (round.Digested + round.Failed > 0 || round.Stopped is not null)
                    log.LogInformation("digesting: {Digested} digested, {Failed} not{Stopped}", round.Digested, round.Failed,
                        round.Stopped is null ? "" : $"; stopped: {round.Stopped}");
                // A full round that went through means more are waiting: carry on without the pause.
                if (round.Stopped is null && round.Digested + round.Failed >= perRound && round.Digested > 0) continue;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception failed) { log.LogError("digest round failed: {Failure}", failed.GetType().Name); }

            try { await Task.Delay(every, clock, stopping); }
            catch (OperationCanceledException) { return; }
        }
    }
}
