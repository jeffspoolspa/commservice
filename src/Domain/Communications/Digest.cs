namespace Domain.Communications;

/// <summary>Whose voice a speaker of a call is: ours, the other party's, or a machine's (a menu, a hold message,
/// a voicemail greeting).</summary>
public enum Side { Us, Customer, Automated, Unknown }

/// <summary>What the one who rang got: a person to talk with, a voicemail box, only a menu, or nobody.</summary>
public enum Reached { Person, Voicemail, Menu, Nobody }

/// <summary>One speaker of a transcript, by the transcriber's label, and who that is as far as the call tells:
/// the side always, the name only when it was said.</summary>
public sealed record SpeakerRead(string Speaker, Side Side, string? Name);

/// <summary>What a reader made of one call's transcript: what it was about, who spoke, and what is owed after it.
/// A reading, not a record: it can be made again from the transcript at any time.</summary>
public sealed record Digest(string Summary, IReadOnlyList<string> Topics, IReadOnlyList<SpeakerRead> Speakers, Reached Reached,
    bool FollowUp, string? FollowUpNote)
{
    /// <summary>How many times one transcript is tried before it is left alone.</summary>
    public const int Tries = 3;
}
