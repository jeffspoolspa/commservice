using System.Text.Json;
using Application.Abstractions;
using Application.Digesting;
using Domain.Communications;
using Providers;

namespace Application.Tests;

public class DigestingTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Digest Read = new("Pat asked for a quote.", ["quote_or_estimate"], [new("A", Side.Us, "Sam"), new("B", Side.Customer, null)], Reached.Person, true, "Send the quote.");

    private sealed class Held : IDigests
    {
        public List<(Guid Id, Direction Direction, string Transcript)> Calls { get; } = [];
        public Dictionary<Guid, DigestHeld> Rows { get; } = [];

        public Task<IReadOnlyList<(Guid Communication, Direction Direction, string Transcript)>> Waiting(int limit, int tries, int version, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(Guid, Direction, string)>>([.. Calls.Where(c => !Rows.TryGetValue(c.Id, out var row) || row.Version != version || (row.Digest is null && row.Attempts < tries)).Take(limit)]);
        public Task<DigestHeld?> Find(Guid communication, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(communication));
        public Task Save(DigestHeld digest, CancellationToken ct) { Rows[digest.Communication] = digest; return Task.CompletedTask; }
    }

    private sealed class Reader(Func<string, Digested> read) : IDigester
    {
        public int Asked { get; private set; }
        public Task<Digested> Digest(Direction direction, string transcript, CancellationToken ct) { Asked++; return Task.FromResult(read(transcript)); }
    }

    private static (Held Held, Guid[] Ids) Calls(int count)
    {
        var held = new Held();
        var ids = Enumerable.Range(1, count).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids) held.Calls.Add((id, Direction.Inbound, "Speaker A: Hi."));
        return (held, ids);
    }

    [Fact]
    public async Task Each_waiting_transcript_is_read_and_held_once()
    {
        var (held, ids) = Calls(3);
        var reader = new Reader(_ => Digested.Made(Read, "m"));
        var digesting = new CallDigesting(held, reader, new Clock(Noon));

        Assert.Equal(new DigestRound(3, 0, null), await digesting.Run(10, 1, default, together: 2));
        Assert.Equal(new DigestRound(0, 0, null), await digesting.Run(10, 1, default));
        Assert.Equal(3, reader.Asked);
        Assert.Equal((Read, "m", 1, (DateTimeOffset?)Noon, 1), (held.Rows[ids[0]].Digest, held.Rows[ids[0]].Model, held.Rows[ids[0]].Version, held.Rows[ids[0]].At, held.Rows[ids[0]].Attempts));
    }

    [Fact]
    public async Task A_transcript_the_reader_refuses_is_tried_three_times_then_left()
    {
        var (held, ids) = Calls(1);
        var reader = new Reader(_ => Digested.Refused("reader 400 context_length_exceeded"));
        var digesting = new CallDigesting(held, reader, new Clock(Noon));

        for (var round = 0; round < 5; round++) await digesting.Run(10, 1, default);

        Assert.Equal(3, reader.Asked);
        Assert.Equal(("reader 400 context_length_exceeded", 3), (held.Rows[ids[0]].Failure, held.Rows[ids[0]].Attempts));
    }

    [Fact]
    public async Task A_reason_that_is_not_the_transcripts_stops_the_round_and_costs_no_try()
    {
        var (held, _) = Calls(4);
        var digesting = new CallDigesting(held, new Reader(_ => Digested.Stopped("reader 429 insufficient_quota")), new Clock(Noon));

        Assert.Equal(new DigestRound(0, 0, "reader 429 insufficient_quota"), await digesting.Run(10, 1, default));
        Assert.Empty(held.Rows);
    }

    [Fact]
    public async Task Asking_for_a_new_version_reads_every_call_again_with_its_tries_afresh()
    {
        var (held, ids) = Calls(1);
        var answers = new Queue<Digested>([Digested.Made(Read, "m"), Digested.Refused("reader_declined"), Digested.Made(Read with { Summary = "Again." }, "m2")]);
        var digesting = new CallDigesting(held, new Reader(_ => answers.Dequeue()), new Clock(Noon));

        await digesting.Run(10, 1, default);
        await digesting.Run(10, 2, default);
        Assert.Equal((2, 1, "reader_declined"), (held.Rows[ids[0]].Version, held.Rows[ids[0]].Attempts, held.Rows[ids[0]].Failure));
        await digesting.Run(10, 2, default);
        Assert.Equal(("Again.", 2, 2), (held.Rows[ids[0]].Digest!.Summary, held.Rows[ids[0]].Version, held.Rows[ids[0]].Attempts));
    }

    private static OpenAiDigester OpenAi(Wire wire, string? key = "sk-test", DigestOptions? how = null) =>
        new(wire, new Monitor<ProviderOptions>(new() { OpenAI = { ApiKey = key, BaseUrl = "https://openai.test" } }),
            new Monitor<DigestOptions>(how ?? new() { Us = "Acme Pools", Topics = ["repair", "billing"], Model = "reader-1" }));

    private static string Answer(string content) => JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });

    [Fact]
    public async Task The_reader_is_asked_for_one_fixed_shape_and_its_answer_becomes_a_digest()
    {
        var wire = new Wire((_, _) => Wire.Json(200, Answer("""
            {"summary":" Pat's pump is loud. Sam will come Friday. ","topics":["repair","repair"],
             "speakers":[{"speaker":"Speaker A","side":"us","name":"Sam"},{"speaker":"B (part 2)","side":"customer","name":""},{"speaker":"C","side":"automated","name":null}],
             "reached":"person","follow_up":true,"follow_up_note":"Visit on Friday."}
            """)));

        var digested = await OpenAi(wire).Digest(Direction.Inbound, "Speaker A: Hi.", default);

        Assert.Equal("reader-1", digested.Model);
        var digest = digested.Digest!;
        Assert.Equal(("Pat's pump is loud. Sam will come Friday.", Reached.Person, true, "Visit on Friday."), (digest.Summary, digest.Reached, digest.FollowUp, digest.FollowUpNote));
        Assert.Equal(["repair"], digest.Topics);
        Assert.Equal([new SpeakerRead("A", Side.Us, "Sam"), new SpeakerRead("B (part 2)", Side.Customer, null), new SpeakerRead("C", Side.Automated, null)], digest.Speakers);

        var (request, body) = wire.Sent.Single();
        Assert.Equal(("https://openai.test/v1/chat/completions", "Bearer sk-test"), (request.RequestUri!.ToString(), request.Headers.Authorization!.ToString()));
        using var sent = JsonDocument.Parse(body);
        Assert.Equal(("reader-1", "low"), (sent.RootElement.GetProperty("model").GetString(), sent.RootElement.GetProperty("reasoning_effort").GetString()));
        var system = sent.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.Contains("a call in to Acme Pools", system);
        Assert.Contains("(they are: \"A\")", system);
        Assert.Equal("Speaker A: Hi.", sent.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
        var schema = sent.RootElement.GetProperty("response_format").GetProperty("json_schema");
        Assert.True(schema.GetProperty("strict").GetBoolean());
        Assert.Equal(["repair", "billing", "other"], schema.GetProperty("schema").GetProperty("properties").GetProperty("topics").GetProperty("items").GetProperty("enum").EnumerateArray().Select(t => t.GetString()!));
    }

    [Theory]
    [InlineData(401, "invalid_api_key", true)]
    [InlineData(429, "insufficient_quota", true)]
    [InlineData(404, "model_not_found", true)]
    [InlineData(400, "unsupported_value", true)]
    [InlineData(400, "context_length_exceeded", false)]
    public async Task Only_a_transcript_too_long_is_the_transcripts_own_fault(int status, string code, bool standing)
    {
        var wire = new Wire((_, _) => Wire.Json(status, "{\"error\":{\"message\":\"heard: my card number is 4111\",\"code\":\"" + code + "\"}}"));
        var digested = await OpenAi(wire).Digest(Direction.Outbound, "Speaker A: Hi.", default);
        Assert.Equal((null, $"reader {status} {code}", standing), (digested.Digest, digested.Failure, digested.Standing));
    }

    [Fact]
    public async Task A_speaker_the_reader_passes_over_is_kept_with_its_side_unknown()
    {
        var wire = new Wire((_, _) => Wire.Json(200, Answer("""
            {"summary":"A chat.","topics":["other"],"speakers":[{"speaker":"A","side":"us","name":null}],"reached":"person","follow_up":false,"follow_up_note":null}
            """)));

        var digested = await OpenAi(wire).Digest(Direction.Inbound, "Speaker A: Hi.\n\nSpeaker B (part 2): Hello: there.\n\nSpeaker A: Bye.", default);

        Assert.Equal([new SpeakerRead("A", Side.Us, null), new SpeakerRead("B (part 2)", Side.Unknown, null)], digested.Digest!.Speakers);
    }

    [Fact]
    public async Task An_answer_that_is_not_the_shape_asked_for_is_a_refusal_not_a_crash()
    {
        Assert.Equal("reader answered what could not be read", (await OpenAi(new Wire((_, _) => Wire.Json(200, Answer("""{"summary":"x"}""")))).Digest(Direction.Inbound, "t", default)).Failure);
        Assert.Equal("reader answered what could not be read", (await OpenAi(new Wire((_, _) => Wire.Json(200, "{}"))).Digest(Direction.Inbound, "t", default)).Failure);
    }

    [Fact]
    public async Task With_no_key_nothing_is_sent()
    {
        var wire = new Wire((_, _) => Wire.Json(200, "{}"));
        var digested = await OpenAi(wire, key: null).Digest(Direction.Inbound, "t", default);
        Assert.Equal(("reader_not_configured", true), (digested.Failure, digested.Standing));
        Assert.Empty(wire.Sent);
    }
}
