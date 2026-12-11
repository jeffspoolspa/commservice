using System.Net.Http.Headers;
using Application.Abstractions;

namespace Providers;

/// <summary>The recording of a call, from RingCentral, by its recording id. Read only.</summary>
public sealed class RingCentralRecordings(IHttpClientFactory clients, RingCentralSession session) : ICallRecordings
{
    public async Task<byte[]?> Fetch(string recordingId, CancellationToken ct)
    {
        var path = $"/restapi/v1.0/account/~/recording/{Uri.EscapeDataString(recordingId)}/content";
        for (var attempt = 1; ; attempt++)
        {
            var (token, why) = await session.Token(ct);
            if (token is null) throw new InvalidOperationException(why);

            using var request = new HttpRequestMessage(HttpMethod.Get, session.Server + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await clients.CreateClient(RingCentralSession.Client).SendAsync(request, ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode) return await response.Content.ReadAsByteArrayAsync(ct);
            if (status == 404) return null;
            if (status == 401 && attempt == 1) { session.Forget(); continue; }
            // 429 included: the round stops and the next one starts where this one left off.
            throw new InvalidOperationException($"ringcentral {status} reading a recording");
        }
    }
}
