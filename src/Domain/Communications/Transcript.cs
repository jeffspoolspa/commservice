namespace Domain.Communications;

/// <summary>One stretch of a call's recording, and who the transcriber heard say it ("A", "B"; not a name).</summary>
public sealed record Spoken(string? Speaker, string Text);

/// <summary>What was said on a call, as text. One line per turn: consecutive stretches by one speaker are one turn.</summary>
public static class Transcript
{
    /// <summary>Recordings longer than this are not sent to be transcribed: the transcriber refuses them.</summary>
    public const int LargestRecordingBytes = 25 * 1024 * 1024;

    /// <summary>How many times one recording is tried before it is left alone.</summary>
    public const int Tries = 3;

    public static string Of(IEnumerable<Spoken> spoken, string? whole)
    {
        var turns = new List<(string Speaker, List<string> Said)>();
        foreach (var stretch in spoken)
        {
            var text = stretch.Text.Trim();
            if (text.Length == 0) continue;
            var speaker = string.IsNullOrWhiteSpace(stretch.Speaker) ? "?" : stretch.Speaker.Trim();
            if (turns.Count > 0 && turns[^1].Speaker == speaker) turns[^1].Said.Add(text);
            else turns.Add((speaker, [text]));
        }
        return turns.Count == 0 ? (whole ?? "").Trim()
            : string.Join("\n\n", turns.Select(turn => $"Speaker {turn.Speaker}: {string.Join(' ', turn.Said)}"));
    }
}
