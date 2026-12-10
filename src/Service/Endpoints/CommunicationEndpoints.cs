using Application.Reads;
using Application.Sending;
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

        // How far the texts and the call log have been read: what a search can and cannot yet show.
        v1.MapGet("/sources", async (Application.Abstractions.ISources sources, CancellationToken ct) =>
        {
            var views = new List<SourceView>();
            foreach (var key in new[] { Domain.Sources.Source.Texts, Domain.Sources.Source.Calls })
            {
                var source = await sources.Get(key, ct);
                views.Add(new SourceView(source.Key, source.ReadThrough, source.LastRunAt, source.LastFailure));
            }
            return Results.Json(views);
        });

        v1.MapGet("/communications/{id:guid}", async (Guid id, CommunicationReads reads, CancellationToken ct) =>
        {
            var found = await reads.One(id, ct);
            return found.IsFailure ? Answers.Refused(found.Error) : Results.Json(CommunicationRead.Of(found.Value));
        });

        v1.MapGet("/communications", async (string? phone, string? email, string? reference, string? channel,
            string? direction, DateTimeOffset? since, DateTimeOffset? until, string? cursor, int? limit,
            CommunicationReads reads, CancellationToken ct) =>
        {
            // The same words the answers use (email, text, call; inbound, outbound), in any case.
            if (!Word<Channel>(channel, out var onChannel)) return Answers.Refused(Application.Errors.Invalid("channel is email, text or call"));
            if (!Word<Direction>(direction, out var inDirection)) return Answers.Refused(Application.Errors.Invalid("direction is inbound or outbound"));
            var page = await reads.Search(new SearchAsk(phone, email, reference, onChannel, inDirection, since, until, cursor, limit), ct);
            return page.IsFailure ? Answers.Refused(page.Error)
                : Results.Json(new PageView([.. page.Value.Communications.Select(CommunicationView.Of)], page.Value.Next));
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
