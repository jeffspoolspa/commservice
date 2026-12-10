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
