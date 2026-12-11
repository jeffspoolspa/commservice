using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Domain.Sources;

namespace Providers;

/// <summary>RingCentral's own records, read a page at a time: the texts of every extension of the company (each
/// one's message store) and the company call log. Translates its words into ours and decides nothing.</summary>
public sealed class RingCentralHistory(IHttpClientFactory clients, RingCentralSession session, TimeProvider clock,
    Microsoft.Extensions.Logging.ILogger<RingCentralHistory>? log = null) : ITextLog, ICallLog
{
    /// <summary>The signed-in user's own extension, as RingCentral spells it.</summary>
    private const string Own = "~";
    private (string[] Ids, DateTimeOffset Until)? _extensions;

    private const int PerPage = 100;

    /// <summary>How many times one page is asked for again after RingCentral says to slow down.</summary>
    private const int Patience = 5;

    public async IAsyncEnumerable<TextSeen> Read(Window window, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var extension in await Extensions(ct))
        {
            var records = Pages($"/restapi/v1.0/account/~/extension/{extension}/message-store?messageType=SMS&availability=Alive{Range(window)}", ct)
                .GetAsyncEnumerator(ct);
            try
            {
                while (true)
                {
                    try { if (!await records.MoveNextAsync()) break; }
                    // An extension that keeps no messages we may read (a menu, a queue, a limited one) is passed by.
                    // Our own is never passed by: if that cannot be read, the read fails.
                    catch (Refused refused) when (extension != Own && refused.Status is 403 or 404)
                    {
                        Log(log, $"texts of extension {extension} cannot be read ({refused.Status}); passed by");
                        break;
                    }
                    if (Text(records.Current) is { } seen) yield return seen;
                }
            }
            finally { await records.DisposeAsync(); }
        }
    }

    /// <summary>Every enabled extension of the company, asked for at most every ten minutes. When the list itself
    /// is refused, the signed-in user's own extension alone: what could be read before can still be read.</summary>
    private async Task<string[]> Extensions(CancellationToken ct)
    {
        if (_extensions is { } known && known.Until > clock.GetUtcNow()) return known.Ids;
        var ids = new List<string>();
        try
        {
            await foreach (var record in Pages("/restapi/v1.0/account/~/extension?status=Enabled", ct))
                if (Word(record, "id") is { } id && id.All(char.IsAsciiDigit)) ids.Add(id);
        }
        catch (Refused refused) when (refused.Status is 403 or 404)
        {
            Log(log, $"the list of extensions cannot be read ({refused.Status}); reading the signed-in user's texts only");
            ids.Clear();
        }
        if (ids.Count == 0) ids.Add(Own);
        _extensions = ([.. ids], clock.GetUtcNow().AddMinutes(10));
        return _extensions.Value.Ids;
    }

    private static void Log(Microsoft.Extensions.Logging.ILogger? log, string message) =>
        Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "{Message}", message);

    /// <summary>RingCentral said no. The message names the path, never what RingCentral wrote.</summary>
    private sealed class Refused(int status, string path) : InvalidOperationException($"ringcentral {status} reading {path}")
    {
        public int Status => status;
    }

    async IAsyncEnumerable<CallSeen> ICallLog.Read(Window window, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var record in Pages($"/restapi/v1.0/account/~/call-log?type=Voice&view=Simple{Range(window)}", ct))
            if (Call(record) is { } seen) yield return seen;
    }

    /// <summary>A message-store record. The text of an SMS is its subject. A record without an id or a time is
    /// passed over: there is nothing to hold it by.</summary>
    internal static TextSeen? Text(JsonElement record)
    {
        if (Word(record, "id") is not { } id || Time(record, "creationTime") is not { } at) return null;
        var inbound = Is(record, "direction", "Inbound");
        // "to" is a list; a text on our line has one other party.
        var to = record.TryGetProperty("to", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
            ? Number(list[0]) : null;
        var from = record.TryGetProperty("from", out var sender) ? Number(sender) : null;
        var delivery = inbound ? TextDelivery.Received : (Word(record, "messageStatus") ?? "").ToLowerInvariant() switch
        {
            "delivered" => TextDelivery.Delivered,
            "deliveryfailed" or "sendingfailed" => TextDelivery.Failed,
            "queued" => TextDelivery.Queued,
            _ => TextDelivery.Sent,
        };
        return new TextSeen(id, inbound ? Direction.Inbound : Direction.Outbound, from, to, Word(record, "subject") ?? "",
            at, delivery, Time(record, "lastModifiedTime"));
    }

    /// <summary>A call-log record, simple view: one row per call.</summary>
    internal static CallSeen? Call(JsonElement record)
    {
        if (Word(record, "id") is not { } id || Time(record, "startTime") is not { } at) return null;
        var duration = record.TryGetProperty("duration", out var seconds) && seconds.TryGetInt32(out var whole) ? whole : 0;
        var recording = record.TryGetProperty("recording", out var kept) && kept.ValueKind == JsonValueKind.Object ? Word(kept, "id") : null;
        return new CallSeen(id, Is(record, "direction", "Inbound") ? Direction.Inbound : Direction.Outbound,
            record.TryGetProperty("from", out var from) ? Number(from) : null,
            record.TryGetProperty("to", out var to) ? Number(to) : null, at, duration, Word(record, "result"), recording);
    }

    private async IAsyncEnumerable<JsonElement> Pages(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            using var document = await Get($"{path}&perPage={PerPage}&page={page}", ct);
            if (!document.RootElement.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("ringcentral answered without records");
            foreach (var record in records.EnumerateArray()) yield return record;
            // A short page is the last one, whatever the paging block does or does not say.
            if (records.GetArrayLength() < PerPage) yield break;
        }
    }

    /// <summary>One GET. Told to slow down (429), it waits as long as RingCentral says and asks again; anything else
    /// that is not a success stops the read, so the window is read again later.</summary>
    private async Task<JsonDocument> Get(string pathAndQuery, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (token, why) = await session.Token(ct);
            if (token is null) throw new InvalidOperationException(why);

            using var request = new HttpRequestMessage(HttpMethod.Get, session.Server + pathAndQuery);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await clients.CreateClient(RingCentralSession.Client).SendAsync(request, ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode) return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));

            if (status == 401 && attempt == 1) { session.Forget(); continue; }
            if (status == 429 && attempt <= Patience)
            {
                // Asking again inside the penalty restarts it, so wait all of it out (30 seconds when not told).
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30);
                await Task.Delay(wait < TimeSpan.FromMinutes(2) ? wait + TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(2), clock, ct);
                continue;
            }
            // The path names no customer; RingCentral's body can, so it is not repeated.
            throw new Refused(status, pathAndQuery.Split('?')[0]);
        }
    }

    private static string Range(Window window) =>
        $"&dateFrom={Uri.EscapeDataString(Iso(window.From))}&dateTo={Uri.EscapeDataString(Iso(window.To))}";

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>A party: its phone number, else its extension (a call between two desks has no number).</summary>
    private static string? Number(JsonElement party) => party.ValueKind != JsonValueKind.Object ? null
        : Word(party, "phoneNumber") ?? (Word(party, "extensionNumber") is { } extension ? $"ext:{extension}" : null);

    /// <summary>A property as text, whether RingCentral sent it as a string or a number (message ids are numbers).</summary>
    private static string? Word(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number &&
        value.ToString() is { Length: > 0 } text ? text : null;

    private static bool Is(JsonElement record, string name, string word) =>
        string.Equals(Word(record, name), word, StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset? Time(JsonElement record, string name) =>
        DateTimeOffset.TryParse(Word(record, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToUniversalTime() : null;
}
