using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Domain.Sources;

namespace Providers;

/// <summary>RingCentral's own records, read a page at a time: the texts of the line's user (the message store) and
/// the company call log. Translates its words into ours and decides nothing.</summary>
public sealed class RingCentralHistory(IHttpClientFactory clients, RingCentralSession session, TimeProvider clock)
    : ITextLog, ICallLog
{
    private const int PerPage = 100;

    /// <summary>How many times one page is asked for again after RingCentral says to slow down.</summary>
    private const int Patience = 5;

    public async IAsyncEnumerable<TextSeen> Read(Window window, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var record in Pages($"/restapi/v1.0/account/~/extension/~/message-store?messageType=SMS&availability=Alive{Range(window)}", ct))
            if (Text(record) is { } seen) yield return seen;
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
            throw new InvalidOperationException($"ringcentral {status} reading {pathAndQuery.Split('?')[0]}");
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
