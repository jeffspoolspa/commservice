using System.Text.Json;
using System.Text.Json.Serialization;
using Application.Abstractions;
using Application.Reads;
using Application.Sending;
using Ledger;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Providers;
using Service.Api;
using Service.Endpoints;

var builder = WebApplication.CreateBuilder(args);

// One JSON object per line, with the request's caller in scope.
builder.Logging.ClearProviders().AddJsonConsole(json => json.IncludeScopes = true);

// Railway injects the port it routes to; locally the Dockerfile's default stands.
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port)
    builder.WebHost.UseUrls($"http://+:{port}");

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
builder.Services.AddSingleton<ITextCarrier, RingCentralTextCarrier>();
builder.Services.AddSingleton<Sender>();
builder.Services.AddSingleton<CommunicationReads>();
builder.Services.AddSingleton<Callers>();

var app = builder.Build();

// The service is its database's only writer and runs as one replica, so it brings its schema up to date first.
await using (var db = await app.Services.GetRequiredService<IDbContextFactory<LedgerDb>>().CreateDbContextAsync())
    await db.Database.MigrateAsync();

if (args is ["callers", .. var rest])
    return await CallerCommands.Run(app.Services, rest);
if (args.Length > 0) { Console.Error.WriteLine("commands: callers add|revoke <name>"); return 2; }

app.MapGet("/health", () => Results.Ok(new { ok = true }));

var v1 = app.MapGroup("/v1").AddEndpointFilter<RequireCaller>();
CommunicationEndpoints.Map(v1);

await app.RunAsync();
return 0;

/// <summary>The wire: camelCase names, enums as camelCase words, in and out.</summary>
static void Wire(JsonOptions json)
{
    json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    json.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
}

public partial class Program;
