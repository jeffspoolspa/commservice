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
/// replica, so one reader. A read that fails is logged by the ingestion and tried again on the next round.</summary>
public sealed class IngestionWorker(Ingestion ingestion, IOptions<IngestionSettings> settings, TimeProvider clock,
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
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                if (settings.Value.Enabled)
                {
                    await ingestion.Texts(stopping);
                    await ingestion.Calls(stopping);
                }
                if (settings.Value.Mailbox) await ingestion.Mails(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            // Anything the ingestion did not answer for itself (the database, say): wait and go round again.
            catch (Exception failed) { log.LogError("ingestion round failed: {Failure}", failed.GetType().Name); }

            try { await Task.Delay(every, clock, stopping); }
            catch (OperationCanceledException) { return; }
        }
    }
}
