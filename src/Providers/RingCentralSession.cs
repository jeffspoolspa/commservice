using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>Our sign-in to RingCentral, shared by everything that asks it anything. A JWT grant buys an access token
/// for the user that owns the line; the token is kept until shortly before it expires.</summary>
public sealed class RingCentralSession(IHttpClientFactory clients, IOptionsMonitor<ProviderOptions> options, TimeProvider clock)
{
    public const string Client = "ringcentral";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Token, DateTimeOffset Expires)? _token;

    public string Server => options.CurrentValue.RingCentral.Server.TrimEnd('/');

    /// <summary>A token RingCentral no longer honours is dropped, so the next ask buys a new one.</summary>
    public void Forget() => _token = null;

    /// <summary>The access token, or why there is none. No token means nothing was asked of RingCentral.</summary>
    public async Task<(string? Token, string? Why)> Token(CancellationToken ct)
    {
        var settings = options.CurrentValue.RingCentral;
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is { } held && held.Expires > clock.GetUtcNow()) return (held.Token, null);

            if (string.IsNullOrWhiteSpace(settings.ClientId) || string.IsNullOrWhiteSpace(settings.ClientSecret) ||
                string.IsNullOrWhiteSpace(settings.Jwt))
                return (null, "Providers:RingCentral needs ClientId, ClientSecret and Jwt");

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Server}/restapi/oauth/token")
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
            catch (HttpRequestException failed) { return (null, $"ringcentral auth: {failed.Message}"); }
            using (response)
            {
                var payload = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode) return (null, $"ringcentral auth {(int)response.StatusCode}: {payload}");

                using var parsed = JsonDocument.Parse(payload);
                var token = parsed.RootElement.GetProperty("access_token").GetString()!;
                var seconds = parsed.RootElement.TryGetProperty("expires_in", out var expires) ? expires.GetInt32() : 3600;
                _token = (token, clock.GetUtcNow().AddSeconds(seconds - 60));
                return (token, null);
            }
        }
        finally { _gate.Release(); }
    }
}
