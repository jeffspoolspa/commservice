using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>What a call to our RingCentral address was.</summary>
/// <summary><see cref="CallMoved"/>: a call got further and is not over; <see cref="CallEnded"/>: one is over.</summary>
public enum PushKind { NotConfigured, NotAuthentic, Texts, CallMoved, CallEnded, Ignored }

/// <summary>
/// RingCentral telling us at once that a text arrived or a call ended, so the history is read then and not at the
/// next round. It keeps one subscription at RingCentral pointing at our address, and says what kind of thing each
/// of its calls is about. Nothing is taken from a call's body but its kind: the record itself is read from the
/// history, as always.
/// </summary>
public sealed class RingCentralPush(IHttpClientFactory clients, RingCentralSession session, RingCentralHistory history,
    IOptionsMonitor<ProviderOptions> options, TimeProvider clock)
{
    /// <summary>How long a subscription is asked for, and how close to its end it is renewed.</summary>
    public static readonly TimeSpan Lasts = TimeSpan.FromDays(7), RenewWithin = TimeSpan.FromDays(2);

    private const string Subscriptions = "/restapi/v1.0/subscription";
    private const string CallsFilter = "/restapi/v1.0/account/~/telephony/sessions";
    private static string TextsFilter(string extension) => $"/restapi/v1.0/account/~/extension/{extension}/message-store/instant?type=SMS";

    /// <summary>What kind of call this is. It is RingCentral's when it carries the word we gave RingCentral.</summary>
    public PushKind Read(string body, string? verification)
    {
        var word = options.CurrentValue.RingCentral.HookToken;
        if (string.IsNullOrWhiteSpace(word)) return PushKind.NotConfigured;
        if (verification is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(verification), Encoding.UTF8.GetBytes(word)))
            return PushKind.NotAuthentic;
        try
        {
            using var parsed = JsonDocument.Parse(body);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Word(root, "event") is not { } about) return PushKind.Ignored;
            if (about.Contains("/message-store", StringComparison.Ordinal)) return PushKind.Texts;
            if (!about.Contains("/telephony/sessions", StringComparison.Ordinal)) return PushKind.Ignored;
            // A call is in the call log only once it is over; its earlier steps are nothing to read there yet.
            return root.TryGetProperty("body", out var session_) && session_.ValueKind == JsonValueKind.Object
                && session_.TryGetProperty("parties", out var parties) && parties.ValueKind == JsonValueKind.Array
                && parties.EnumerateArray().Any(party => party.ValueKind == JsonValueKind.Object
                    && party.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object
                    && string.Equals(Word(status, "code"), "Disconnected", StringComparison.OrdinalIgnoreCase))
                ? PushKind.CallEnded : PushKind.CallMoved;
        }
        catch (JsonException) { return PushKind.Ignored; }
    }

    /// <summary>Sees that RingCentral has one live subscription for <paramref name="address"/>: keeps the one there
    /// is, renews it near its end, or asks for a new one. Answers with what it found or did, for the log; the
    /// sentence never holds the word we gave RingCentral.</summary>
    public async Task<(bool On, string Said)> Ensure(string address, CancellationToken ct)
    {
        var word = options.CurrentValue.RingCentral.HookToken;
        if (string.IsNullOrWhiteSpace(word)) return (false, "Providers:RingCentral:HookToken is not set");

        var (status, body) = await Send(HttpMethod.Get, Subscriptions, null, ct);
        if (status != 200) return (false, $"ringcentral {status} listing subscriptions{Code(body)}");

        string? live = null;
        DateTimeOffset? ends = null;
        using (var listed = JsonDocument.Parse(body))
        {
            if (listed.RootElement.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array)
                foreach (var record in records.EnumerateArray())
                {
                    if (!record.TryGetProperty("deliveryMode", out var mode) || mode.ValueKind != JsonValueKind.Object
                        || !string.Equals(Word(mode, "address"), address, StringComparison.OrdinalIgnoreCase)
                        || Word(record, "id") is not { } id) continue;
                    var active = string.Equals(Word(record, "status"), "Active", StringComparison.OrdinalIgnoreCase);
                    // One is kept. Another of ours, or one RingCentral has stopped calling, is taken away.
                    if (active && live is null) (live, ends) = (id, Time(record, "expirationTime"));
                    else await Send(HttpMethod.Delete, $"{Subscriptions}/{Uri.EscapeDataString(id)}", null, ct);
                }
        }

        if (live is not null)
        {
            if (ends is { } end && end - clock.GetUtcNow() > RenewWithin) return (true, $"subscription kept, until {end:u}");
            (status, body) = await Send(HttpMethod.Post, $"{Subscriptions}/{Uri.EscapeDataString(live)}/renew", null, ct);
            if (status == 200) return (true, "subscription renewed");
            await Send(HttpMethod.Delete, $"{Subscriptions}/{Uri.EscapeDataString(live)}", null, ct);
        }

        // RingCentral refuses the whole subscription when it refuses one thing in it, so less is asked for until
        // it agrees: every extension's texts and the company's calls, then without the calls, then our own line.
        var all = (await history.Extensions(ct)).Select(TextsFilter).ToArray();
        var own = new[] { TextsFilter("~") };
        var refusals = new List<string>();
        foreach (var (what, filters) in new (string, string[])[]
                 {
                     ("texts of every extension and calls", [.. all, CallsFilter]), ("texts of every extension", all),
                     ("texts of our own line and calls", [.. own, CallsFilter]), ("texts of our own line", own),
                 })
        {
            var ask = JsonSerializer.Serialize(new
            {
                eventFilters = filters,
                deliveryMode = new { transportType = "WebHook", address, verificationToken = word },
                expiresIn = (int)Lasts.TotalSeconds,
            });
            (status, body) = await Send(HttpMethod.Post, Subscriptions, ask, ct);
            if (status is 200 or 201) return (true, $"subscribed to {what}" + (refusals.Count == 0 ? "" : $" (refused: {string.Join("; ", refusals)})"));
            refusals.Add($"{what}: {status}{Code(body)}");
            if (status is 401 or 429 or >= 500) break;
        }
        return (false, $"ringcentral refused the subscription ({string.Join("; ", refusals)})");
    }

    private async Task<(int Status, string Body)> Send(HttpMethod method, string path, string? json, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (token, why) = await session.Token(ct);
            if (token is null) return (0, why ?? "");
            using var request = new HttpRequestMessage(method, session.Server + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            try
            {
                using var response = await clients.CreateClient(RingCentralSession.Client).SendAsync(request, ct);
                if ((int)response.StatusCode == 401 && attempt == 1) { session.Forget(); continue; }
                return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            }
            catch (HttpRequestException) { return (0, ""); }
        }
    }

    /// <summary>RingCentral's code for a refusal and its sentence, cut short. A refused subscription names filters
    /// and permissions, never a customer.</summary>
    private static string Code(string body)
    {
        try
        {
            using var parsed = JsonDocument.Parse(body);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "";
            var said = $"{Word(root, "errorCode")} {Word(root, "message")}".Trim();
            return said.Length == 0 ? "" : " " + (said.Length > 240 ? said[..240] : said);
        }
        catch (JsonException) { return ""; }
    }

    private static string? Word(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
        && value.ToString() is { Length: > 0 } text ? text : null;

    private static DateTimeOffset? Time(JsonElement record, string name) =>
        DateTimeOffset.TryParse(Word(record, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToUniversalTime() : null;
}
