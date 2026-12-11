using Application.Abstractions;
using Application.Transcribing;
using Domain.Communications;
using Providers;

namespace Application.Tests;

public class TranscriptionTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class Held : ITranscripts
    {
        public List<(Guid Id, string RecordingId)> Calls { get; } = [];
        public Dictionary<Guid, TranscriptHeld> Rows { get; } = [];

        public Task<IReadOnlyList<(Guid Communication, string RecordingId)>> Waiting(int limit, int tries, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(Guid, string)>>([.. Calls.Where(c => !Rows.TryGetValue(c.Id, out var row) || (row.Text is null && row.Attempts < tries)).Take(limit)]);
        public Task<TranscriptHeld?> Find(Guid communication, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(communication));
        public Task Save(TranscriptHeld transcript, CancellationToken ct) { Rows[transcript.Communication] = transcript; return Task.CompletedTask; }
    }

    private sealed class Recordings(Func<string, byte[]?> fetch) : ICallRecordings
    {
        public List<string> Asked { get; } = [];
        public Task<byte[]?> Fetch(string recordingId, CancellationToken ct) { Asked.Add(recordingId); return Task.FromResult(fetch(recordingId)); }
    }

    private sealed class Transcriber(Func<byte[], Heard> hear) : ITranscriber
    {
        public int Heard { get; private set; }
        public Task<Heard> Hear(byte[] recording, CancellationToken ct) { Heard++; return Task.FromResult(hear(recording)); }
    }

    private static (Held Held, Guid[] Ids) Calls(int count)
    {
        var held = new Held();
        var ids = Enumerable.Range(1, count).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < count; i++) held.Calls.Add((ids[i], $"rec-{i + 1}"));
        return (held, ids);
    }

    [Fact]
    public async Task Each_waiting_recording_is_fetched_transcribed_and_held_once()
    {
        var (held, ids) = Calls(2);
        var transcriber = new Transcriber(_ => Heard.Said("Speaker A: hello", "model-x"));
        var transcription = new Transcription(held, new Recordings(_ => [1, 2, 3]), transcriber, new Clock(Noon));

        Assert.Equal(new TranscriptionRound(2, 0, null), await transcription.Run(5, default));
        Assert.Equal(("Speaker A: hello", "model-x", Noon, 1), (held.Rows[ids[0]].Text, held.Rows[ids[0]].Model, held.Rows[ids[0]].At, held.Rows[ids[0]].Attempts));
        Assert.Equal(new TranscriptionRound(0, 0, null), await transcription.Run(5, default));
        Assert.Equal(2, transcriber.Heard);
    }

    [Fact]
    public async Task A_recording_that_is_gone_or_too_large_is_never_sent_and_never_tried_again()
    {
        var (held, ids) = Calls(2);
        var transcriber = new Transcriber(_ => Heard.Said("x", "m"));
        var transcription = new Transcription(held, new Recordings(id => id == "rec-1" ? null : new byte[Transcript.LargestRecordingBytes + 1]), transcriber, new Clock(Noon));

        Assert.Equal(new TranscriptionRound(0, 2, null), await transcription.Run(5, default));
        Assert.Equal(("recording_gone", "recording_too_large"), (held.Rows[ids[0]].Failure, held.Rows[ids[1]].Failure));
        Assert.Equal(0, transcriber.Heard);
        Assert.Equal(new TranscriptionRound(0, 0, null), await transcription.Run(5, default));
    }

    [Fact]
    public async Task A_recording_the_transcriber_refuses_is_tried_three_times_then_left()
    {
        var (held, ids) = Calls(1);
        var transcriber = new Transcriber(_ => Heard.Refused("transcriber 400"));
        var transcription = new Transcription(held, new Recordings(_ => [1]), transcriber, new Clock(Noon));

        for (var round = 0; round < 5; round++) await transcription.Run(5, default);

        Assert.Equal(3, transcriber.Heard);
        Assert.Equal(("transcriber 400", 3, null), (held.Rows[ids[0]].Failure, held.Rows[ids[0]].Attempts, held.Rows[ids[0]].Text));
    }

    [Fact]
    public async Task A_reason_that_is_not_the_recordings_stops_the_round_and_costs_no_try()
    {
        var (held, _) = Calls(3);
        var transcriber = new Transcriber(_ => Heard.Stopped("transcriber 401"));
        var transcription = new Transcription(held, new Recordings(_ => [1]), transcriber, new Clock(Noon));

        Assert.Equal(new TranscriptionRound(0, 0, "transcriber 401"), await transcription.Run(5, default));
        Assert.Equal(1, transcriber.Heard);
        Assert.Empty(held.Rows);
    }

    [Fact]
    public async Task When_the_carrier_refuses_a_recording_the_round_stops()
    {
        var (held, _) = Calls(2);
        var recordings = new Recordings(_ => throw new InvalidOperationException("ringcentral 429 reading a recording"));
        var transcription = new Transcription(held, recordings, new Transcriber(_ => Heard.Said("x", "m")), new Clock(Noon));

        Assert.Equal(new TranscriptionRound(0, 0, "ringcentral 429 reading a recording"), await transcription.Run(5, default));
        Assert.Single(recordings.Asked);
        Assert.Empty(held.Rows);
    }

    private static OpenAiTranscriber OpenAi(Wire wire, string? key = "sk-test") =>
        new(wire, new Monitor<ProviderOptions>(new() { OpenAI = { ApiKey = key, BaseUrl = "https://openai.test" } }));

    [Fact]
    public async Task The_transcriber_is_sent_the_recording_and_its_answer_becomes_turns()
    {
        var wire = new Wire((_, _) => Wire.Json(200, """
            {"text":"Hi. Hello. Bye.","segments":[{"speaker":"A","text":" Hi.","start":0.0,"end":1.0},{"speaker":"B","text":"Hello."},{"speaker":"B","text":"Bye."}]}
            """));

        var heard = await OpenAi(wire).Hear([1, 2, 3], default);

        Assert.Equal(("Speaker A: Hi.\n\nSpeaker B: Hello. Bye.", "gpt-4o-transcribe-diarize"), (heard.Text, heard.Model));
        var (request, body) = wire.Sent.Single();
        Assert.Equal(("https://openai.test/v1/audio/transcriptions", "Bearer sk-test"), (request.RequestUri!.ToString(), request.Headers.Authorization!.ToString()));
        Assert.Contains("gpt-4o-transcribe-diarize", body);
        Assert.Contains("diarized_json", body);
        Assert.Contains("name=chunking_strategy", body.Replace("\"", ""));
    }

    [Theory]
    [InlineData(401, true)]
    [InlineData(429, true)]
    [InlineData(503, true)]
    [InlineData(400, false)]
    public async Task A_refusal_says_whether_it_is_the_recordings_and_repeats_none_of_the_transcribers_words(int status, bool standing)
    {
        var wire = new Wire((_, _) => Wire.Json(status, """{"error":{"message":"heard: my card number is 4111"}}"""));
        var heard = await OpenAi(wire).Hear([1], default);
        Assert.Equal((null, $"transcriber {status}", standing), (heard.Text, heard.Failure, heard.Standing));
    }

    [Fact]
    public async Task With_no_key_nothing_is_sent()
    {
        var wire = new Wire((_, _) => Wire.Json(200, "{}"));
        var heard = await OpenAi(wire, key: null).Hear([1], default);
        Assert.Equal(("transcriber_not_configured", true), (heard.Failure, heard.Standing));
        Assert.Empty(wire.Sent);
    }
}
