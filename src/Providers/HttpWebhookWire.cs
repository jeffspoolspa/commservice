using System.Text;
using Application.Abstractions;

namespace Providers;

/// <summary>Posts a notice to a subscriber's address. Nothing of the answer is kept but its status.</summary>
public sealed class HttpWebhookWire(IHttpClientFactory clients) : IWebhookWire
{
    public const string Client = "webhooks";

    public async Task<string?> Post(string url, IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await clients.CreateClient(Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return response.IsSuccessStatusCode ? null : $"answered {(int)response.StatusCode}";
    }
}
