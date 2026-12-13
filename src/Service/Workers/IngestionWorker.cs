using Application.Ingesting;
using Microsoft.Extensions.Options;

namespace Service.Workers;

public sealed class IngestionSettings
{
    public const string Section = "Ingestion";

    /// <summary>Off unless turned on: a service with no RingCentral keys has nothing to read.</summary>
    public bool Enabled { get; set; }

    /// <summary>Also read the mailbox. Off unless turned on: it needs the Gmail service account.</summary>
    public bool Mailbox { get; set; }

    public int EveryMinutes { get; set; } = 5;
}

/// <summary>Reads the texts, the call log and the mailbox to the present, then again every few minutes. The service runs as one
/// replica, so one reader. Between rounds it reads the texts or the calls when the carrier says something happened
/// (<see cref="SyncSignal"/>); those reads run here too, so no history is ever read by two at once. A read that fails is logged by the ingestion and tried again on the next round.</summary>
public sealed class IngestionWorker(Ingestion ingestion, SyncSignal signal, IOptions<IngestionSettings> settings, TimeProvider clock,
    ILogger<IngestionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!settings.Value.Enabled && !settings.Value.Mailbox)
        {
            log.LogInformation("ingestion is off (Ingestion:Enabled, Ingestion:Mailbox)");
            return;
        }
        var every = TimeSpan.FromMinutes(Math.Max(1, settings.Value.EveryMinutes));
        var round = clock.GetUtcNow();
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                if (clock.GetUtcNow() >= round)
                {
                    if (settings.Value.Enabled)
                    {
                        await ingestion.Texts(stopping);
                        await ingestion.Calls(stopping);
                        signal.RoundRan();
                    }
                    if (settings.Value.Mailbox) await ingestion.Mails(stopping);
                    round = clock.GetUtcNow() + every;
                }
                else
                    // Taken even when the reads are off, so an ask never stays owed.
                    foreach (var what in signal.Due())
                        if (settings.Value.Enabled)
                            _ = what == Quick.Texts ? await ingestion.Texts(stopping) : await ingestion.Calls(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            // Anything the ingestion did not answer for itself (the database, say): wait and go round again.
            catch (Exception failed)
            {
                log.LogError("ingestion round failed: {Failure}", failed.GetType().Name);
                if (clock.GetUtcNow() >= round) round = clock.GetUtcNow() + every;
            }

            // Until the next round, or the next read asked for, or a new ask: whichever is first.
            var asked = signal.Asked;
            var wake = signal.Next is { } next && next < round ? next : round;
            if (wake - clock.GetUtcNow() is var wait && wait <= TimeSpan.Zero) continue;
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            await Task.WhenAny(Task.Delay(wait, clock, waiting.Token), asked);
            waiting.Cancel();
            if (stopping.IsCancellationRequested) return;
        }
    }
}

public sealed class PushSettings
{
    public const string Section = "Push";

    /// <summary>Ask RingCentral to call us when a text arrives or a call ends.</summary>
    public bool Enabled { get; set; }

    /// <summary>Our public address for those calls, whole: https://…/v1/hooks/ringcentral.</summary>
    public string Address { get; set; } = "";

    public int EveryMinutes { get; set; } = 30;
}

/// <summary>Keeps RingCentral's subscription to our address alive: looks at it when the service starts and every
/// half hour, renewing it or asking again. Without it nothing is lost: the rounds still read everything.</summary>
public sealed class PushWorker(Providers.RingCentralPush push, IOptions<PushSettings> settings, TimeProvider clock,
    ILogger<PushWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!settings.Value.Enabled || string.IsNullOrWhiteSpace(settings.Value.Address))
        {
            log.LogInformation("push is off (Push:Enabled, Push:Address)");
            return;
        }
        try
        {
            // RingCentral calls our address while it is being asked, so the service must be answering first.
            await Task.Delay(TimeSpan.FromSeconds(20), clock, stopping);
            string? last = null;
            while (!stopping.IsCancellationRequested)
            {
                var (on, said) = (false, "");
                try { (on, said) = await push.Ensure(settings.Value.Address, stopping); }
                catch (Exception failed) when (failed is not OperationCanceledException) { said = failed.GetType().Name; }
                // Said once, and again only when it changes.
                if (said != last) { if (on) log.LogInformation("push: {Said}", said); else log.LogWarning("push is not on: {Said}", said); }
                last = said;
                await Task.Delay(on ? TimeSpan.FromMinutes(Math.Max(5, settings.Value.EveryMinutes)) : TimeSpan.FromMinutes(5), clock, stopping);
            }
        }
        catch (OperationCanceledException) { }
    }
}
