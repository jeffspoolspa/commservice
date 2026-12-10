using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>RingCentral SMS. A JWT grant buys an access token for the user that owns the line; the token is kept
/// until shortly before it expires. Accepted means RingCentral took the text, not that it was delivered.</summary>
public sealed class RingCentralTextCarrier(IHttpClientFactory clients, IOptionsMonitor<ProviderOptions> options,
    RingCentralSession session) : ITextCarrier
{
    public const string Client = RingCentralSession.Client;

    public async Task<ProviderAnswer> Send(Communication text, CancellationToken ct)
    {
        var body = ((TextContent)text.Content).Body;
        var settings = options.CurrentValue;

        if (!string.IsNullOrWhiteSpace(settings.Outbox))
            return await Outbox.Write(settings.Outbox, text, "txt", $"from: {text.From}\nto: {text.To}\n\n{body}", ct);

        var (token, why) = await session.Token(ct);
        if (token is null) return ProviderAnswer.NotTaken(why!);

        // "~" is the JWT's own extension, and that user owns the line, so no extension lookup is needed.
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{settings.RingCentral.Server.TrimEnd('/')}/restapi/v1.0/account/~/extension/~/sms")
        {
            Content = JsonContent.Create(new
            {
                from = new { phoneNumber = text.From },
                to = new[] { new { phoneNumber = text.To } },
                text = body,
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await clients.CreateClient(Client).SendAsync(request, ct);
        var payload = await response.Content.ReadAsStringAsync(ct);
        // A token RingCentral no longer honours is dropped, so the caller's repeat buys a new one.
        if ((int)response.StatusCode == 401) session.Forget();
        return ProviderAnswer.Of((int)response.StatusCode, Id(payload), $"ringcentral {(int)response.StatusCode}: {payload}");
    }

    private static string? Id(string payload)
    {
        try
        {
            using var parsed = JsonDocument.Parse(payload);
            return parsed.RootElement.ValueKind == JsonValueKind.Object &&
                   parsed.RootElement.TryGetProperty("id", out var id) ? id.ToString() : null;
        }
        catch (JsonException) { return null; }
    }
}
