using System.Text.Json;
using Application.Abstractions;
using Application.Notifying;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Service.Endpoints;

namespace Service.Workers;

public sealed class NoticeSettings
{
    public const string Section = "Notices";

    public bool Enabled { get; set; } = true;

    /// <summary>How often the notices that are due are looked for.</summary>
    public int EverySeconds { get; set; } = 2;

    /// <summary>Also let a webhook be a plain http address or a host on this machine. For local runs only.</summary>
    public bool AllowInsecure { get; set; }
}

/// <summary>A notice's body: what happened, and the communication as the API shows it, without its content.</summary>
public sealed class NoticeBodies(ILedger ledger, IOptions<JsonOptions> json) : INoticeBodies
{
    public async Task<string?> Of(NoticeDue notice, CancellationToken ct) =>
        await ledger.Find(notice.Communication, ct) is not { } communication ? null
            : JsonSerializer.Serialize(new NoticeView(notice.Id, notice.Type, notice.CreatedAt, CommunicationView.Of(communication)), json.Value.SerializerOptions);
}

/// <summary>Delivers the notices owed to subscribers, every couple of seconds.</summary>
public sealed class NoticeWorker(Delivering delivering, IOptions<NoticeSettings> settings, TimeProvider clock, ILogger<NoticeWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!settings.Value.Enabled)
        {
            log.LogInformation("notices are off (Notices:Enabled)");
            return;
        }
        var every = TimeSpan.FromSeconds(Math.Clamp(settings.Value.EverySeconds, 1, 60));
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var round = await delivering.Run(100, stopping);
                if (round.Failed > 0) log.LogWarning("notices: {Delivered} delivered, {Failed} not taken", round.Delivered, round.Failed);
                else if (round.Delivered > 0) log.LogInformation("notices: {Delivered} delivered", round.Delivered);
                if (round.Delivered >= 100) continue;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception failed) { log.LogError("notice round failed: {Failure}", failed.GetType().Name); }

            try { await Task.Delay(every, clock, stopping); }
            catch (OperationCanceledException) { return; }
        }
    }
}
