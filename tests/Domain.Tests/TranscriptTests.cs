using Domain.Communications;

namespace Domain.Tests;

public class TranscriptTests
{
    [Fact]
    public void Consecutive_stretches_by_one_speaker_are_one_turn()
    {
        var text = Transcript.Of([new("A", " Thanks for calling. "), new("A", "How can I help?"), new("B", "My pool is green."), new("A", "Okay.")], "ignored");
        Assert.Equal("Speaker A: Thanks for calling. How can I help?\n\nSpeaker B: My pool is green.\n\nSpeaker A: Okay.", text);
    }

    [Fact]
    public void Silence_is_left_out_and_an_unnamed_speaker_is_a_question_mark()
    {
        Assert.Equal("Speaker ?: Hello.", Transcript.Of([new(null, "Hello."), new("A", "  ")], null));
    }

    [Fact]
    public void With_no_stretches_the_whole_text_stands()
    {
        Assert.Equal("Hello there.", Transcript.Of([], " Hello there. "));
        Assert.Equal("", Transcript.Of([], null));
    }
}
