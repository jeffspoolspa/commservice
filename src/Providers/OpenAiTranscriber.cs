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

    /// <summary>The transcriber refuses a recording much longer than this, so a longer one is sent in pieces.</summary>
    public static readonly TimeSpan LongestPiece = TimeSpan.FromMinutes(15);

    public async Task<Heard> Hear(byte[] recording, CancellationToken ct)
    {
        var settings = options.CurrentValue.OpenAI;
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) return Heard.Stopped("transcriber_not_configured");

        // What cannot be cut here (not an MP3) is sent whole, and is refused if it is too long.
        var pieces = Mp3.Pieces(recording, LongestPiece) ?? [recording];
        var spoken = new List<Spoken>();
        var whole = new List<string>();
        var before = 0d;
        for (var piece = 0; piece < pieces.Count; piece++)
        {
            var (said, text, refusal) = await Piece(pieces[piece], settings, ct);
            if (refusal is not null) return refusal;
            // The voices are told apart afresh in each piece: speaker A of one is not known to be A of the next.
            // Its times count from the piece's own start, so what played before it is added.
            var (part, earlier) = (piece + 1, before);
            spoken.AddRange(pieces.Count == 1 ? said : said.Select(s => s with
            {
                Speaker = $"{s.Speaker ?? "?"} (part {part})", Start = s.Start + earlier, End = s.End + earlier,
            }));
            if (!string.IsNullOrWhiteSpace(text)) whole.Add(text.Trim());
            if (pieces.Count > 1) before += Mp3.Seconds(pieces[piece].Span);
        }
        var turns = Transcript.Turns(spoken);
        var transcript = Transcript.Text(turns, string.Join(' ', whole));
        return transcript.Length == 0 ? Heard.Refused("nothing_heard") : Heard.Said(transcript, settings.Model, turns);
    }

    private async Task<(List<Spoken> Spoken, string? Text, Heard? Refusal)> Piece(ReadOnlyMemory<byte> recording, OpenAiOptions settings, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var file = new ReadOnlyMemoryContent(recording);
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
        var body = await response.Content.ReadAsStringAsync(ct);
        // Not this recording's fault: the key, the allowance, or OpenAI itself.
        if (status is 401 or 403 or 429 or >= 500) return ([], null, Heard.Stopped($"transcriber {status}{Code(body)}"));
        if (!response.IsSuccessStatusCode) return ([], null, Heard.Refused($"transcriber {status}{Code(body)}"));

        try
        {
            using var answer = JsonDocument.Parse(body);
            var root = answer.RootElement;
            var spoken = root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array
                ? segments.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object)
                    .Select(s => new Spoken(Word(s, "speaker"), Word(s, "text") ?? "", Number(s, "start"), Number(s, "end"))).ToList()
                : [];
            return (spoken, Word(root, "text"), null);
        }
        catch (JsonException) { return ([], null, Heard.Refused("transcriber answered what could not be read")); }
    }

    /// <summary>OpenAI's one-word code for a refusal (never its sentence, which can quote the call).</summary>
    private static string Code(string body)
    {
        try
        {
            using var answer = JsonDocument.Parse(body);
            return answer.RootElement.ValueKind == JsonValueKind.Object && answer.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object && (Word(error, "code") ?? Word(error, "type")) is { Length: > 0 and <= 60 } word
                && word.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? $" {word}" : "";
        }
        catch (JsonException) { return ""; }
    }

    private static double? Number(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? Math.Round(number, 2) : null;

    private static string? Word(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
