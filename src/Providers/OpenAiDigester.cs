using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Application.Abstractions;
using Domain.Communications;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>OpenAI's reading of a call's transcript: what it was about, who spoke, what is owed. It is asked for an
/// answer of one fixed shape and that answer is translated into ours; nothing is decided here. Its words about a
/// refusal can quote the call, so only its status and one-word code are repeated.</summary>
public sealed class OpenAiDigester(IHttpClientFactory clients, IOptionsMonitor<ProviderOptions> options, IOptionsMonitor<DigestOptions> reading) : IDigester
{
    /// <summary>A transcript longer than this is read only this far: days of talk, or not a call.</summary>
    public const int LongestTranscript = 300_000;

    public async Task<Digested> Digest(Direction direction, string transcript, CancellationToken ct)
    {
        var (settings, how) = (options.CurrentValue.OpenAI, reading.CurrentValue);
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) return Digested.Stopped("reader_not_configured");

        var labels = Labels(transcript);
        var topics = how.Topics.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct().ToArray();
        var ask = new JsonObject
        {
            ["model"] = how.Model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = Instructions(how.Us, direction, topics, labels) },
                new JsonObject { ["role"] = "user", ["content"] = transcript.Length > LongestTranscript ? transcript[..LongestTranscript] : transcript }),
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "call_digest", ["strict"] = true, ["schema"] = Shape(topics) },
            },
        };
        if (!string.IsNullOrWhiteSpace(how.Effort)) ask["reasoning_effort"] = how.Effort.Trim();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{settings.BaseUrl.TrimEnd('/')}/v1/chat/completions")
        {
            Content = new StringContent(ask.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        using var response = await clients.CreateClient(OpenAiTranscriber.Client).SendAsync(request, ct);
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            var code = Code(body);
            // Only a transcript too long for the reader is the transcript's own fault. Anything else (the key, the
            // allowance, a model or a word the reader does not know) would be the same for every call.
            return status == 400 && code is " context_length_exceeded" or " string_above_max_length"
                ? Digested.Refused($"reader {status}{code}") : Digested.Stopped($"reader {status}{code}");
        }

        try
        {
            using var answer = JsonDocument.Parse(body);
            var message = answer.RootElement.GetProperty("choices")[0].GetProperty("message");
            if (Word(message, "refusal") is { Length: > 0 }) return Digested.Refused("reader_declined");
            using var read = JsonDocument.Parse(Word(message, "content") ?? "");
            var root = read.RootElement;
            var speakers = root.GetProperty("speakers").EnumerateArray()
                .Select(s => new SpeakerRead(Label(Word(s, "speaker") ?? "?"), One<Side>(Word(s, "side"), Side.Unknown), Blank(Word(s, "name")))).ToList();
            // A speaker the reader passed over is still a speaker: its side is not known.
            speakers.AddRange(labels.Except(speakers.Select(s => s.Speaker)).Select(label => new SpeakerRead(label, Side.Unknown, null)));
            var summary = (Word(root, "summary") ?? "").Trim();
            if (summary.Length == 0) return Digested.Refused("reader answered nothing");
            return Digested.Made(new Digest(summary,
                [.. root.GetProperty("topics").EnumerateArray().Select(t => t.GetString()).OfType<string>().Distinct()],
                speakers, One<Reached>(Word(root, "reached"), Reached.Nobody),
                root.GetProperty("follow_up").ValueKind == JsonValueKind.True, Blank(Word(root, "follow_up_note"))), how.Model);
        }
        catch (Exception unreadable) when (unreadable is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            return Digested.Refused("reader answered what could not be read");
        }
    }

    /// <summary>The speaker labels of a transcript, in the order they first speak.</summary>
    private static List<string> Labels(string transcript) =>
        [.. transcript.Split("\n\n").Select(turn => turn.StartsWith("Speaker ", StringComparison.Ordinal) && turn.IndexOf(": ", StringComparison.Ordinal) is > 8 and <= 40 and var colon
            ? turn[8..colon] : null).OfType<string>().Distinct()];

    private static string Instructions(string us, Direction direction, string[] topics, List<string> labels)
    {
        var we = string.IsNullOrWhiteSpace(us) ? "the business" : us.Trim();
        // The carrier's direction is of one leg of the call and is sometimes the wrong way round.
        var rang = (direction == Direction.Inbound
            ? $"The phone system has it as a call in to {we}" : $"The phone system has it as a call out from {we}")
            + ", which is sometimes the wrong way round: where the transcript shows who rang whom, go by the transcript.";
        return $"""
            You read the transcript of one recorded phone call of {we}. {rang}
            Each paragraph is one turn, labelled by a machine that told the voices apart: "Speaker A: ...". The labels are not names.
            A long call comes in parts and the labels start afresh in each: "A (part 2)" need not be the voice of "A (part 1)".
            Answer only from what the transcript says.
            - summary: two or three plain sentences on what the call was about and how it ended.
            - topics: {(topics.Length == 0 ? "a few short topic words." : "the one to three allowed topics that fit best; \"other\" only when none fits, and then alone.")}
            - speakers: every speaker label of the transcript, once each, none left out, written without the word "Speaker" exactly as it stands{(labels.Count == 0 ? "" : $" (they are: {string.Join(", ", labels.Select(l => $"\"{l}\""))})")}. side is "us" for a person of {we}, "customer" for the other party whoever they are, "automated" for a menu, a hold message, a voicemail greeting or any recorded announcement, "unknown" when the call does not tell. name is the person's name only when it is said in the call, otherwise null.
            - reached: what the one who rang got: "person" when they talked with a live person, "voicemail" when they got a voicemail box, "menu" when they got no further than a menu or hold, "nobody" otherwise.
            - follow_up: true when someone promised, or plainly needs, a further action after the call. follow_up_note says it in one sentence, otherwise null.
            """;
    }

    private static JsonObject Shape(string[] topics)
    {
        JsonObject Words(params string[] allowed) => new() { ["type"] = "string", ["enum"] = new JsonArray([.. allowed.Select(a => (JsonNode)a)]) };
        JsonObject Maybe() => new() { ["type"] = new JsonArray("string", "null") };
        JsonObject Record(JsonObject properties) => new()
        {
            ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false,
            ["required"] = new JsonArray([.. properties.Select(p => (JsonNode)p.Key)]),
        };
        return Record(new()
        {
            ["summary"] = new JsonObject { ["type"] = "string" },
            ["topics"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = topics.Length == 0 ? new JsonObject { ["type"] = "string" } : Words([.. topics.Append("other").Distinct()]),
            },
            ["speakers"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = Record(new()
                {
                    ["speaker"] = new JsonObject { ["type"] = "string" },
                    ["side"] = Words("us", "customer", "automated", "unknown"),
                    ["name"] = Maybe(),
                }),
            },
            ["reached"] = Words("person", "voicemail", "menu", "nobody"),
            ["follow_up"] = new JsonObject { ["type"] = "boolean" },
            ["follow_up_note"] = Maybe(),
        });
    }

    /// <summary>The label as the transcript's turns carry it: without the word "Speaker".</summary>
    private static string Label(string speaker)
    {
        var label = speaker.Trim();
        return label.StartsWith("Speaker ", StringComparison.OrdinalIgnoreCase) ? label[8..].Trim() : label;
    }

    private static T One<T>(string? word, T otherwise) where T : struct, Enum =>
        Enum.TryParse<T>(word, ignoreCase: true, out var value) && Enum.IsDefined(value) ? value : otherwise;

    private static string? Blank(string? word) => string.IsNullOrWhiteSpace(word) ? null : word.Trim();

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

    private static string? Word(JsonElement record, string name) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
