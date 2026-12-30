using Application.Reads;
using Application.Sending;
using Application.Suppressing;
using Domain.Communications;
using Service.Api;

namespace Service.Endpoints;

public static class CommunicationEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapPost("/texts", async (HttpContext http, SendText ask, Sender sender, CancellationToken ct) =>
            Answers.OfSend(await sender.Text(RequireCaller.Of(http), Answers.Key(http), ask, ct)));

        v1.MapPost("/emails", async (HttpContext http, SendEmail ask, Sender sender, CancellationToken ct) =>
            Answers.OfSend(await sender.Email(RequireCaller.Of(http), Answers.Key(http), ask, ct)));

        v1.MapPost("/calls", async (HttpContext http, PlaceCall ask, Sender sender, Service.Workers.CallWatchSignal watch, CancellationToken ct) =>
        {
            var placed = await sender.Call(RequireCaller.Of(http), Answers.Key(http), ask, ct);
            // The call is followed from now, not from the watcher's next look.
            watch.Wake();
            return Answers.OfSend(placed);
        });

        // A caller's webhooks: where it is told, the moment it happens, of what comes in and what changes.
        v1.MapPost("/webhooks", async (HttpContext http, AddWebhook ask, Application.Notifying.Subscribing subscribing,
            Microsoft.Extensions.Options.IOptions<Service.Workers.NoticeSettings> settings, CancellationToken ct) =>
        {
            var made = await subscribing.Add(RequireCaller.Of(http), ask.Url, ask.Events, settings.Value.AllowInsecure, ct);
            return made.IsFailure ? Answers.Refused(made.Error) : Results.Json(WebhookView.Of(made.Value, withSecret: true), statusCode: 201);
        });

        v1.MapGet("/webhooks", async (HttpContext http, Application.Notifying.Subscribing subscribing, CancellationToken ct) =>
            Results.Json(new { webhooks = (await subscribing.Of(RequireCaller.Of(http), ct)).Select(s => WebhookView.Of(s)) }));

        v1.MapDelete("/webhooks/{id:guid}", async (HttpContext http, Guid id, Application.Notifying.Subscribing subscribing, CancellationToken ct) =>
        {
            var removed = await subscribing.Remove(RequireCaller.Of(http), id, ct);
            return removed.IsFailure ? Answers.Refused(removed.Error) : Results.NoContent();
        });

        // How far the texts and the call log have been read: what a search can and cannot yet show.
        v1.MapGet("/sources", async (Application.Abstractions.ISources sources, CancellationToken ct) =>
        {
            var views = new List<SourceView>();
            foreach (var key in new[] { Domain.Sources.Source.Texts, Domain.Sources.Source.Calls, Domain.Sources.Source.Mailbox })
            {
                var source = await sources.Get(key, ct);
                views.Add(new SourceView(source.Key, source.ReadThrough, source.LastRunAt, source.LastFailure));
            }
            return Results.Json(views);
        });

        v1.MapGet("/suppressions", async (string? phone, string? email, SuppressionBook book, CancellationToken ct) =>
        {
            var held = await book.For(phone, email, ct);
            return held.IsFailure ? Answers.Refused(held.Error) : Results.Json(held.Value.Select(SuppressionView.Of));
        });

        v1.MapPost("/suppressions", async (Suppress ask, SuppressionBook book, CancellationToken ct) =>
        {
            var made = await book.Add(ask, ct);
            return made.IsFailure ? Answers.Refused(made.Error) : Results.Json(SuppressionView.Of(made.Value));
        });

        v1.MapDelete("/suppressions", async (string? phone, string? email, SuppressionBook book, CancellationToken ct) =>
        {
            var lifted = await book.Lift(phone, email, ct);
            return lifted.IsFailure ? Answers.Refused(lifted.Error) : Results.Json(new { lifted = lifted.Value });
        });

        v1.MapGet("/communications/{id:guid}", async (Guid id, CommunicationReads reads,
            Application.Abstractions.ITranscripts transcripts, Application.Abstractions.IDigests digests, CancellationToken ct) =>
        {
            var found = await reads.One(id, ct);
            if (found.IsFailure) return Answers.Refused(found.Error);
            if (found.Value.Channel != Channel.Call) return Results.Json(CommunicationRead.Of(found.Value));
            return Results.Json(CommunicationRead.Of(found.Value, await transcripts.Find(id, ct), await digests.Find(id, ct)));
        });

        // The carrier's recording of a call, as it holds it. Nothing is kept here: it is fetched when asked for.
        v1.MapGet("/communications/{id:guid}/recording", async (Guid id, CommunicationReads reads,
            Application.Abstractions.ICallRecordings recordings, CancellationToken ct) =>
        {
            var found = await reads.One(id, ct);
            if (found.IsFailure) return Answers.Refused(found.Error);
            if ((found.Value.Content as CallContent)?.RecordingId is not { } recordingId) return Answers.Refused(Application.Errors.NoRecording);
            try
            {
                return await recordings.Fetch(recordingId, ct) is { } audio
                    ? Results.File(audio, "audio/mpeg") : Answers.Refused(Application.Errors.NoRecording);
            }
            catch (InvalidOperationException) { return Results.Problem("the carrier did not give the recording", statusCode: 502); }
        });

        v1.MapGet("/communications", async (string? phone, string? email, string? reference, string? channel,
            string? direction, DateTimeOffset? since, DateTimeOffset? until, string? cursor, int? limit, Guid? thread,
            CommunicationReads reads, CancellationToken ct) =>
        {
            // The same words the answers use (email, text, call; inbound, outbound), in any case.
            if (!Word<Channel>(channel, out var onChannel)) return Answers.Refused(Application.Errors.Invalid("channel is email, text or call"));
            if (!Word<Direction>(direction, out var inDirection)) return Answers.Refused(Application.Errors.Invalid("direction is inbound or outbound"));
            var page = await reads.Search(new SearchAsk(phone, email, reference, onChannel, inDirection, since, until, cursor, limit, thread), ct);
            return page.IsFailure ? Answers.Refused(page.Error)
                : Results.Json(new PageView([.. page.Value.Communications.Select(CommunicationView.Of)], page.Value.Next));
        });
    }

    /// <summary>Resend's webhook. No caller key: the call is Resend's when its signature says so. Any 2xx tells
    /// Resend it arrived; anything else and it calls again later.</summary>
    public static void MapHooks(WebApplication app)
    {
        // RingCentral's webhook. No caller key: the call is RingCentral's when it carries the word we gave it. When
        // RingCentral is first told of our address it sends a token to be handed straight back, before it has the word.
        app.MapPost("/v1/hooks/ringcentral", async (HttpRequest request, HttpResponse response, Providers.RingCentralPush push,
            Application.Ingesting.SyncSignal signal, Service.Workers.CallWatchSignal watch, CancellationToken ct) =>
        {
            if (request.Headers["Validation-Token"].ToString() is { Length: > 0 and <= 200 } validation
                && validation.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~' or '+' or '/' or '='))
            {
                response.Headers["Validation-Token"] = validation;
                return Results.Ok();
            }
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(ct);
            switch (push.Read(body, request.Headers["Verification-Token"]))
            {
                case Providers.PushKind.NotConfigured: return Results.Problem("push is not configured", statusCode: 503);
                case Providers.PushKind.NotAuthentic: return Results.Problem("not from the carrier", statusCode: 401);
                case Providers.PushKind.Texts:
                    signal.Ask(Application.Ingesting.Quick.Texts, TimeSpan.FromSeconds(1));
                    return Results.Json(new { taken = "texts" });
                case Providers.PushKind.CallMoved:
                    // Some call got further. If it is one we placed, the watcher asks where it is now.
                    watch.Wake();
                    return Results.Json(new { taken = "call" });
                case Providers.PushKind.CallEnded:
                    watch.Wake();
                    // The call log takes a little while to hold a call that has just ended, so it is read twice.
                    signal.Ask(Application.Ingesting.Quick.Calls, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(75));
                    return Results.Json(new { taken = "calls" });
                default: return Results.Json(new { taken = "ignored" });
            }
        });

        app.MapPost("/v1/hooks/resend", async (HttpRequest request, Providers.ResendCallbacks callbacks,
            Application.Callbacks.EmailReports reports, CancellationToken ct) =>
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(ct);
            var call = callbacks.Read(body, request.Headers["svix-id"], request.Headers["svix-timestamp"], request.Headers["svix-signature"]);
            switch (call.Kind)
            {
                case Providers.CallbackKind.NotConfigured: return Results.Problem("callbacks are not configured", statusCode: 503);
                case Providers.CallbackKind.NotAuthentic: return Results.Problem("not signed by the provider", statusCode: 401);
                case Providers.CallbackKind.Ignored: return Results.Json(new { taken = "ignored" });
                default:
                    var outcome = await reports.Take(call.Seen!, ct);
                    return Results.Json(new { taken = outcome.ToString().ToLowerInvariant() });
            }
        });
    }

    /// <summary>An absent word is no filter; a word that is not one of the enum's names is refused (a number is not a name).</summary>
    private static bool Word<TEnum>(string? word, out TEnum? value) where TEnum : struct, Enum
    {
        value = null;
        if (string.IsNullOrWhiteSpace(word)) return true;
        if (!word.All(char.IsLetter) || !Enum.TryParse<TEnum>(word, ignoreCase: true, out var parsed)) return false;
        value = parsed;
        return true;
    }
}
