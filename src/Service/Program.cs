using System.Text.Json;
using System.Text.Json.Serialization;
using Application.Abstractions;
using Application.Ingesting;
using Application.Reads;
using Application.Sending;
using Ledger;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Providers;
using Service.Api;
using Service.Endpoints;
using Service.Workers;

var builder = WebApplication.CreateBuilder(args);

// One JSON object per line, with the request's caller in scope.
builder.Logging.ClearProviders().AddJsonConsole(json => json.IncludeScopes = true);

// Railway injects the port it routes to; locally the Dockerfile's default stands.
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port)
    builder.WebHost.UseUrls($"http://+:{port}");

// What is not a secret is kept in settings.json, beside the service; a variable still wins over it.
builder.Configuration
    .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "settings.json"), optional: true)
    .AddEnvironmentVariables();

builder.Services.ConfigureHttpJsonOptions(Wire);

builder.Services.AddDbContextFactory<LedgerDb>(options => options.UseNpgsql(
    builder.Configuration.GetConnectionString("Ledger") is { Length: > 0 } connection ? connection
        : throw new InvalidOperationException("ConnectionStrings:Ledger is not configured"),
    npgsql =>
    {
        npgsql.MigrationsHistoryTable(LedgerDb.MigrationsTable, LedgerDb.Schema);
        npgsql.EnableRetryOnFailure();
    }));
builder.Services.Configure<ProviderOptions>(builder.Configuration.GetSection(ProviderOptions.Section));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient(ResendEmailSender.Client, client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient(RingCentralTextCarrier.Client, client => client.Timeout = TimeSpan.FromSeconds(30));
// Read once: a sender that is set wrongly stops the host here, before anything is sent under it.
builder.Services.AddSingleton(
    (builder.Configuration.GetSection(SenderSettings.Section).Get<SenderSettings>() ?? new SenderSettings()).Book());
builder.Services.AddSingleton<ILedger, PostgresLedger>();
builder.Services.AddSingleton<IEmailSender, ResendEmailSender>();
builder.Services.AddSingleton<RingCentralSession>();
builder.Services.AddSingleton<ITextCarrier, RingCentralTextCarrier>();
builder.Services.AddSingleton<ICallCarrier, RingCentralCallCarrier>();
builder.Services.AddSingleton<RingCentralHistory>();
builder.Services.AddSingleton<ITextLog>(sp => sp.GetRequiredService<RingCentralHistory>());
builder.Services.AddSingleton<ICallLog>(sp => sp.GetRequiredService<RingCentralHistory>());
builder.Services.AddSingleton<IMailbox, GmailMailbox>();
builder.Services.AddSingleton<IMailbox, ResendInbox>();
builder.Services.AddHttpClient(GmailMailbox.Client, client => client.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<ISources, PostgresSources>();
builder.Services.AddSingleton<Ingestion>();
builder.Services.AddSingleton<SyncSignal>();
builder.Services.AddSingleton<Application.Calling.CallWatching>();
builder.Services.AddSingleton<CallWatchSignal>();
builder.Services.Configure<CallWatchSettings>(builder.Configuration.GetSection(CallWatchSettings.Section));
builder.Services.AddHostedService<CallWatchWorker>();
builder.Services.AddSingleton<RingCentralPush>();
builder.Services.Configure<PushSettings>(builder.Configuration.GetSection(PushSettings.Section));
builder.Services.AddHostedService<PushWorker>();
builder.Services.Configure<IngestionSettings>(builder.Configuration.GetSection(IngestionSettings.Section));
builder.Services.AddHostedService<IngestionWorker>();
builder.Services.AddSingleton<ITranscripts, PostgresTranscripts>();
builder.Services.AddSingleton<ICallRecordings, RingCentralRecordings>();
builder.Services.AddSingleton<ITranscriber, OpenAiTranscriber>();
// A long recording takes minutes to transcribe.
builder.Services.AddHttpClient(OpenAiTranscriber.Client, client => client.Timeout = TimeSpan.FromMinutes(10));
builder.Services.AddSingleton<Application.Transcribing.Transcription>();
builder.Services.Configure<TranscriptionSettings>(builder.Configuration.GetSection(TranscriptionSettings.Section));
builder.Services.AddHostedService<TranscriptionWorker>();
builder.Services.AddSingleton<IDigests, PostgresDigests>();
builder.Services.AddSingleton<IDigester, OpenAiDigester>();
builder.Services.Configure<DigestOptions>(builder.Configuration.GetSection(DigestOptions.Section));
builder.Services.AddSingleton<Application.Digesting.CallDigesting>();
builder.Services.Configure<DigestSettings>(builder.Configuration.GetSection(DigestSettings.Section));
builder.Services.AddHostedService<DigestWorker>();
builder.Services.AddSingleton<PostgresNotices>();
builder.Services.AddSingleton<INotices>(sp => sp.GetRequiredService<PostgresNotices>());
builder.Services.AddSingleton<ISubscriptions>(sp => sp.GetRequiredService<PostgresNotices>());
builder.Services.AddSingleton<IWebhookWire, HttpWebhookWire>();
// A subscriber's address is never followed elsewhere, and is given ten seconds to take a notice.
builder.Services.AddHttpClient(HttpWebhookWire.Client, client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<INoticeBodies, NoticeBodies>();
builder.Services.AddSingleton<Application.Notifying.Subscribing>();
builder.Services.AddSingleton<Application.Notifying.Delivering>();
builder.Services.Configure<NoticeSettings>(builder.Configuration.GetSection(NoticeSettings.Section));
builder.Services.AddHostedService<NoticeWorker>();
builder.Services.AddSingleton<ISuppressions, PostgresSuppressions>();
builder.Services.AddSingleton<Application.Suppressing.SuppressionBook>();
builder.Services.AddSingleton<Application.Callbacks.EmailReports>();
builder.Services.AddSingleton<ResendCallbacks>();
builder.Services.AddSingleton<Sender>();
builder.Services.AddSingleton<CommunicationReads>();
builder.Services.AddSingleton<Callers>();

var app = builder.Build();

// The service is its database's only writer and runs as one replica, so it brings its schema up to date first.
await using (var db = await app.Services.GetRequiredService<IDbContextFactory<LedgerDb>>().CreateDbContextAsync())
    await db.Database.MigrateAsync();

if (args is ["callers", .. var rest])
    return await CallerCommands.Run(app.Services, rest);
if (args is ["sync", var what and ("texts" or "calls" or "mail")])
{
    // One read to the present, by hand: the first backfill, or a look at why the worker's reads fail.
    var ingestion = app.Services.GetRequiredService<Ingestion>();
    var report = what switch
    {
        "texts" => await ingestion.Texts(CancellationToken.None),
        "calls" => await ingestion.Calls(CancellationToken.None),
        _ => await ingestion.Mail(CancellationToken.None),
    };
    Console.WriteLine($"{report.Source}: {report.Seen} seen, {report.Added} added, {report.Changed} changed, read through {report.ReadThrough:u}"
        + (report.Failure is null ? "" : $"; stopped: {report.Failure}"));
    return report.Failure is null ? 0 : 1;
}
if (args.Length > 0) { Console.Error.WriteLine("commands: callers add|revoke <name> · sync texts|calls|mail"); return 2; }

app.MapGet("/health", () => Results.Ok(new { ok = true }));

var v1 = app.MapGroup("/v1").AddEndpointFilter<RequireCaller>();
CommunicationEndpoints.Map(v1);
CommunicationEndpoints.MapHooks(app);
AdminEndpoints.Map(app, builder.Configuration.GetSection(AdminSettings.Section).Get<AdminSettings>() ?? new AdminSettings());

await app.RunAsync();
return 0;

/// <summary>The wire: camelCase names, enums as camelCase words, in and out.</summary>
static void Wire(JsonOptions json)
{
    json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    json.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
}

public partial class Program;
