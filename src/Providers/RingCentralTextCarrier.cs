using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>RingCentral SMS. A JWT grant buys an access token for the user that owns the line; the token is kept
/// until shortly before it expires. Accepted means RingCentral took the text, not that it was delivered.</summary>
public sealed class RingCentralTextCarrier(IHttpClientFactory clients, IOptionsMonitor<ProviderOptions> options,
    TimeProvider clock) : ITextCarrier
{
    public const string Client = "ringcentral";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Token, DateTimeOffset Expires)? _token;

    public async Task<ProviderAnswer> Send(Communication text, CancellationToken ct)
    {
        var body = ((TextContent)text.Content).Body;
        var settings = options.CurrentValue;

        if (!string.IsNullOrWhiteSpace(settings.Outbox))
            return await Outbox.Write(settings.Outbox, text, "txt", $"from: {text.From}\nto: {text.To}\n\n{body}", ct);

        var (token, refusal) = await Token(settings.RingCentral, ct);
        if (token is null) return refusal!;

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
        if ((int)response.StatusCode == 401) _token = null;
        return ProviderAnswer.Of((int)response.StatusCode, Id(payload), $"ringcentral {(int)response.StatusCode}: {payload}");
    }

    /// <summary>The access token, or why there is none. No token means nothing was sent: NotTaken.</summary>
    private async Task<(string? Token, ProviderAnswer? Refusal)> Token(RingCentralOptions settings, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is { } held && held.Expires > clock.GetUtcNow()) return (held.Token, null);

            if (string.IsNullOrWhiteSpace(settings.ClientId) || string.IsNullOrWhiteSpace(settings.ClientSecret) ||
                string.IsNullOrWhiteSpace(settings.Jwt))
                return (null, ProviderAnswer.NotTaken("Providers:RingCentral needs ClientId, ClientSecret and Jwt"));

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{settings.Server.TrimEnd('/')}/restapi/oauth/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = settings.Jwt,
                }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ClientId}:{settings.ClientSecret}")));

            HttpResponseMessage response;
            try { response = await clients.CreateClient(Client).SendAsync(request, ct); }
            catch (HttpRequestException failed) { return (null, ProviderAnswer.NotTaken($"ringcentral auth: {failed.Message}")); }
            using (response)
            {
                var payload = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                    return (null, ProviderAnswer.NotTaken($"ringcentral auth {(int)response.StatusCode}: {payload}"));

                using var parsed = JsonDocument.Parse(payload);
                var token = parsed.RootElement.GetProperty("access_token").GetString()!;
                var seconds = parsed.RootElement.TryGetProperty("expires_in", out var expires) ? expires.GetInt32() : 3600;
                _token = (token, clock.GetUtcNow().AddSeconds(seconds - 60));
                return (token, null);
            }
        }
        finally { _gate.Release(); }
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
