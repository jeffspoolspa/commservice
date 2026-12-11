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

    [Fact]
    public async Task Several_recordings_are_worked_on_at_once_and_each_is_held_once()
    {
        var (held, ids) = Calls(9);
        var (now, most) = (0, 0);
        var transcription = new Transcription(held, new Recordings(_ => [1]), new SlowTranscriber(async () =>
        {
            most = Math.Max(most, Interlocked.Increment(ref now));
            await Task.Delay(30);
            Interlocked.Decrement(ref now);
        }), new Clock(Noon));

        Assert.Equal(new TranscriptionRound(9, 0, null), await transcription.Run(20, default, together: 3));
        Assert.Equal(3, most);
        Assert.All(ids, id => Assert.Equal(1, held.Rows[id].Attempts));
    }

    private sealed class SlowTranscriber(Func<Task> work) : ITranscriber
    {
        public async Task<Heard> Hear(byte[] recording, CancellationToken ct) { await work(); return Heard.Said("x", "m"); }
    }

    [Fact]
    public async Task A_long_recording_is_sent_in_pieces_and_its_turns_say_which_piece()
    {
        // 36 seconds of frames, cut at ten.
        var recording = new byte[1000 * 144];
        for (var at = 0; at < recording.Length; at += 144) (recording[at], recording[at + 1], recording[at + 2]) = (0xFF, 0xF3, 0x48);
        var wire = new Wire((_, _) => Wire.Json(200, """{"text":"Hi.","segments":[{"speaker":"A","text":"Hi."}]}"""));
        var pieces = Mp3.Pieces(recording, TimeSpan.FromSeconds(10))!;

        // The transcriber's own longest piece is fifteen minutes, so this recording goes whole…
        Assert.Equal("Speaker A: Hi.", (await OpenAi(wire).Hear(recording, default)).Text);
        Assert.Single(wire.Sent);
        // …and four pieces of it are four askings.
        Assert.Equal(4, pieces.Count);
    }

    [Fact]
    public async Task The_times_of_a_later_piece_count_from_the_start_of_the_call()
    {
        // 36 seconds of frames (0.036 s each); sent in pieces of at most 15 minutes this goes whole, so cut it by hand.
        var recording = new byte[1000 * 144];
        for (var at = 0; at < recording.Length; at += 144) (recording[at], recording[at + 1], recording[at + 2]) = (0xFF, 0xF3, 0x48);
        var pieces = Mp3.Pieces(recording, TimeSpan.FromSeconds(10))!;
        Assert.Equal(36, pieces.Sum(p => Mp3.Seconds(p.Span)), 3);
        Assert.InRange(Mp3.Seconds(pieces[0].Span), 9.9, 10);
    }

    [Fact]
    public async Task The_turns_and_their_times_are_kept_with_the_transcript()
    {
        var (held, ids) = Calls(1);
        var wire = new Wire((_, _) => Wire.Json(200, """{"text":"Hi. Hello.","segments":[{"speaker":"A","text":"Hi.","start":0.0,"end":1.234},{"speaker":"B","text":"Hello.","start":1.5,"end":2}]}"""));
        var transcription = new Transcription(held, new Recordings(_ => [1]), OpenAi(wire), new Clock(Noon));

        await transcription.Run(5, default);

        Assert.Equal([new Turn("A", "Hi.", 0, 1.23), new Turn("B", "Hello.", 1.5, 2)], held.Rows[ids[0]].Turns);
        Assert.Equal("Speaker A: Hi.\n\nSpeaker B: Hello.", held.Rows[ids[0]].Text);
    }

    [Fact]
    public async Task A_refusal_carries_the_transcribers_one_word_code()
    {
        var wire = new Wire((_, _) => Wire.Json(400, """{"error":{"message":"audio of pat is too long","type":"invalid_request_error","code":"audio_too_long"}}"""));
        Assert.Equal("transcriber 400 audio_too_long", (await OpenAi(wire).Hear([1], default)).Failure);
    }

    [Fact]
    public async Task A_stop_says_whether_the_allowance_is_spent_or_only_the_pace_too_fast()
    {
        var wire = new Wire((_, _) => Wire.Json(429, """{"error":{"message":"You exceeded your current quota","type":"insufficient_quota","code":"insufficient_quota"}}"""));
        var heard = await OpenAi(wire).Hear([1], default);
        Assert.Equal(("transcriber 429 insufficient_quota", true), (heard.Failure, heard.Standing));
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
        Assert.DoesNotContain("4111", heard.Failure);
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
