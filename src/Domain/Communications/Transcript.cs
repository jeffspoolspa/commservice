namespace Domain.Communications;

/// <summary>One stretch of a call's recording, and who the transcriber heard say it ("A", "B"; not a name).</summary>
public sealed record Spoken(string? Speaker, string Text, double? Start = null, double? End = null);

/// <summary>One turn of a call: everything one speaker said before another spoke, and when in the recording
/// (seconds from its start) where the transcriber said so.</summary>
public sealed record Turn(string Speaker, string Text, double? Start, double? End);

/// <summary>What was said on a call, as text. One line per turn: consecutive stretches by one speaker are one turn.</summary>
public static class Transcript
{
    /// <summary>A recording larger than this is not transcribed: hours of talk, or not a call at all.</summary>
    public const int LargestRecordingBytes = 100 * 1024 * 1024;

    /// <summary>How many times one recording is tried before it is left alone.</summary>
    public const int Tries = 3;

    public static IReadOnlyList<Turn> Turns(IEnumerable<Spoken> spoken)
    {
        var turns = new List<Turn>();
        foreach (var stretch in spoken)
        {
            var text = stretch.Text.Trim();
            if (text.Length == 0) continue;
            var speaker = string.IsNullOrWhiteSpace(stretch.Speaker) ? "?" : stretch.Speaker.Trim();
            if (turns.Count > 0 && turns[^1].Speaker == speaker)
                turns[^1] = turns[^1] with { Text = $"{turns[^1].Text} {text}", Start = turns[^1].Start ?? stretch.Start, End = stretch.End ?? turns[^1].End };
            else turns.Add(new(speaker, text, stretch.Start, stretch.End));
        }
        return turns;
    }

    /// <summary>The turns as one text, a paragraph each; with no turns, the transcriber's whole text.</summary>
    public static string Text(IReadOnlyList<Turn> turns, string? whole) => turns.Count == 0 ? (whole ?? "").Trim()
        : string.Join("\n\n", turns.Select(turn => $"Speaker {turn.Speaker}: {turn.Text}"));

    public static string Of(IEnumerable<Spoken> spoken, string? whole) => Text(Turns(spoken), whole);
}
