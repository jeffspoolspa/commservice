using System.Net.Http.Headers;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>OpenAI's transcription of a recording, with the speakers told apart. Translates its answer into ours
/// and decides nothing. Its words about a refusal can quote the call, so only its status is repeated.</summary>
public sealed class OpenAiTranscriber(IHttpClientFactory clients, IOptionsMonitor<ProviderOptions> options) : ITranscriber
{
    public const string Client = "openai";

    public async Task<Heard> Hear(byte[] recording, CancellationToken ct)
    {
        var settings = options.CurrentValue.OpenAI;
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) return Heard.Stopped("transcriber_not_configured");

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(recording);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        form.Add(file, "file", "recording.mp3");
        form.Add(new StringContent(settings.Model), "model");
        form.Add(new StringContent("diarized_json"), "response_format");
        form.Add(new StringContent("en"), "language");
        form.Add(new StringContent("auto"), "chunking_strategy");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{settings.BaseUrl.TrimEnd('/')}/v1/audio/transcriptions") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        using var response = await clients.CreateClient(Client).SendAsync(request, ct);
        var status = (int)response.StatusCode;
        // Not this recording's fault: the key, the allowance, or OpenAI itself.
        if (status is 401 or 403 or 429 or >= 500) return Heard.Stopped($"transcriber {status}");
        if (!response.IsSuccessStatusCode) return Heard.Refused($"transcriber {status}");

        try
        {
            using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = answer.RootElement;
            var spoken = root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array
                ? segments.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object)
                    .Select(s => new Spoken(Word(s, "speaker"), Word(s, "text") ?? "")).ToList()
                : [];
            var text = Transcript.Of(spoken, Word(root, "text"));
            return text.Length == 0 ? Heard.Refused("nothing_heard") : Heard.Said(text, settings.Model);
        }
        catch (JsonException) { return Heard.Refused("transcriber answered what could not be read"); }
    }

    private static string? Word(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
