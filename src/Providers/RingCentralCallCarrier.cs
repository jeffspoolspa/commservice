using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>RingCentral RingOut: it rings the staff phone, and when that is answered it rings the customer, who sees
/// our line. Accepted means RingCentral started ringing, not that anyone spoke.</summary>
public sealed class RingCentralCallCarrier(IHttpClientFactory clients, IOptionsMonitor<ProviderOptions> options,
    RingCentralSession session) : ICallCarrier
{
    public async Task<ProviderAnswer> Place(Communication call, CancellationToken ct)
    {
        var ring = ((CallContent)call.Content).Ring;
        var settings = options.CurrentValue;

        if (!string.IsNullOrWhiteSpace(settings.Outbox))
            return await Outbox.Write(settings.Outbox, call, "call.txt", $"ring: {ring}\nthen: {call.To}\nshowing: {call.From}\n", ct);

        var (token, why) = await session.Token(ct);
        if (token is null) return ProviderAnswer.NotTaken(why!);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{session.Server}/restapi/v1.0/account/~/extension/~/ring-out")
        {
            Content = JsonContent.Create(new
            {
                from = new { phoneNumber = ring },
                to = new { phoneNumber = call.To },
                callerId = new { phoneNumber = call.From },
                // The staff member hears "press 1 to connect" before the customer is rung.
                playPrompt = true,
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await clients.CreateClient(RingCentralSession.Client).SendAsync(request, ct);
        var payload = await response.Content.ReadAsStringAsync(ct);
        if ((int)response.StatusCode == 401) session.Forget();
        return ProviderAnswer.Of((int)response.StatusCode, Id(payload), $"ringcentral {(int)response.StatusCode}: {payload}");
    }

    private const string Prefix = "ringout:";

    /// <summary>RingCentral keeps a status for each of the two phones of a RingOut. It has no word for ringing:
    /// a phone is being reached (InProgress), has answered (Success), has hung up after talking (Finished), or
    /// was not reached, with a word for why.</summary>
    public async Task<CallProgressSeen?> Progress(string providerId, CancellationToken ct)
    {
        // Not a request RingCentral took (a local run's file, say): there is nothing to ask about.
        if (!providerId.StartsWith(Prefix, StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(options.CurrentValue.Outbox))
            return CallProgressSeen.NoLongerKept;

        var (token, _) = await session.Token(ct);
        if (token is null) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{session.Server}/restapi/v1.0/account/~/extension/~/ring-out/{Uri.EscapeDataString(providerId[Prefix.Length..])}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await clients.CreateClient(RingCentralSession.Client).SendAsync(request, ct);
            var status = (int)response.StatusCode;
            if (status == 401) session.Forget();
            // RingCentral drops a request's status some time after both phones are reached, even mid-call.
            if (status == 404) return CallProgressSeen.NoLongerKept;
            if (!response.IsSuccessStatusCode) return null;
            using var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return parsed.RootElement.ValueKind == JsonValueKind.Object && parsed.RootElement.TryGetProperty("status", out var said)
                && said.ValueKind == JsonValueKind.Object ? Progress(Word(said, "callerStatus"), Word(said, "calleeStatus"), Word(said, "callStatus")) : null;
        }
        catch (Exception failed) when (failed is HttpRequestException or JsonException || failed is TaskCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    /// <summary>The two phones' statuses in our words. The phone rung first is RingCentral's "caller", the one we
    /// are calling its "callee". Null when RingCentral said nothing we know how to read.</summary>
    internal static CallProgressSeen? Progress(string? first, string? to, string? whole)
    {
        static bool Is(string? word, string what) => string.Equals(word, what, StringComparison.OrdinalIgnoreCase);
        static bool Unreached(string? word) => word is { Length: > 0 } && !Is(word, "InProgress") && !Is(word, "Success") && !Is(word, "Finished");

        // Its word for a state it does not know says nothing; its word for a call it has let go of says only that.
        if (Is(first, "Invalid") || Is(to, "Invalid")) return null;
        if (Is(first, "NoSessionFound") || Is(to, "NoSessionFound")) return CallProgressSeen.NoLongerKept;
        if (Is(first, "Finished") || Is(to, "Finished")) return new(CallProgress.Ended);
        // A word that is none of reaching, answered or finished is why a phone was not reached. The first phone's
        // word comes first: when it did not answer, the other was never rung.
        if (Unreached(first)) return new(CallProgress.Ended, first);
        if (Unreached(to)) return new(CallProgress.Ended, to);
        if (Unreached(whole)) return new(CallProgress.Ended, whole);
        if (Is(first, "InProgress")) return new(CallProgress.RingingFirst);
        if (Is(first, "Success")) return Is(to, "Success") ? new(CallProgress.Connected) : Is(to, "InProgress") ? new(CallProgress.RingingTo) : null;
        return null;
    }

    private static string? Word(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Id(string payload)
    {
        try
        {
            using var parsed = JsonDocument.Parse(payload);
            return parsed.RootElement.ValueKind == JsonValueKind.Object &&
                   parsed.RootElement.TryGetProperty("id", out var id) && id.ToString() is { Length: > 0 } text ? $"ringout:{text}" : null;
        }
        catch (JsonException) { return null; }
    }
}
