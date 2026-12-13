using Application.Calling;
using Microsoft.Extensions.Options;

namespace Service.Workers;

public sealed class CallWatchSettings
{
    public const string Section = "CallWatch";

    /// <summary>Follow the calls we place while they are going on.</summary>
    public bool Enabled { get; set; }

    /// <summary>How often the carrier is asked about a call that is under way.</summary>
    public int EverySeconds { get; set; } = 3;
}

/// <summary>Wakes the watcher: a call was just placed, or the carrier said some call got further.</summary>
public sealed class CallWatchSignal
{
    private TaskCompletionSource _woken = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Wake() => Interlocked.Exchange(ref _woken, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>Done at the next wake. Take it before looking, so a wake during the look is not missed.</summary>
    public Task Woken => Volatile.Read(ref _woken).Task;
}

/// <summary>Follows placed calls (<see cref="CallWatching"/>): every few seconds while one is under way, and
/// otherwise only when woken, with a slow look in between for a call placed before a restart.</summary>
public sealed class CallWatchWorker(CallWatching watching, CallWatchSignal signal, IOptions<CallWatchSettings> settings,
    TimeProvider clock, ILogger<CallWatchWorker> log) : BackgroundService
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!settings.Value.Enabled)
        {
            log.LogInformation("call watching is off (CallWatch:Enabled)");
            return;
        }
        var every = TimeSpan.FromSeconds(Math.Clamp(settings.Value.EverySeconds, 2, 60));
        while (!stopping.IsCancellationRequested)
        {
            var woken = signal.Woken;
            var underWay = 0;
            try { underWay = await watching.Run(stopping); }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception failed) { log.LogError("call watching failed: {Failure}", failed.GetType().Name); }

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var pause = Task.Delay(underWay > 0 ? every : Idle, clock, waiting.Token);
            // With a call under way the pause is kept whole, so a burst of the carrier's news is not a burst of asks.
            await (underWay > 0 ? Task.WhenAny(pause) : Task.WhenAny(pause, woken));
            waiting.Cancel();
        }
    }
}
