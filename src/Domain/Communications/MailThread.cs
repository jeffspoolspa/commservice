using System.Text.RegularExpressions;

namespace Domain.Communications;

/// <summary>Where an email sits among the emails it belongs with, by the ids mail programs give them:
/// <see cref="MessageId"/> is its own (null until a provider says it), <see cref="Answers"/> are the emails before
/// it, oldest first, the last being the one it answers.</summary>
public sealed partial record MailThread(string? MessageId, IReadOnlyList<string> Answers)
{
    /// <summary>The most emails an answer names: the first of the thread, and the latest.</summary>
    public const int Most = 20;

    private const int Longest = 250;

    /// <summary>Every id this email carries, its own first.</summary>
    public IReadOnlyList<string> Named => MessageId is null ? Answers : [MessageId, .. Answers];

    /// <summary>True when the two are of one thread: one answers the other, or both answer the same email, held here
    /// or not.</summary>
    public bool Meets(MailThread other) => Named.Intersect(other.Named).Any();

    [GeneratedRegex(@"<[^<>\s]+>")]
    private static partial Regex Ids();

    /// <summary>From an email's own headers, which a stranger wrote: only what has the shape of an id is taken.
    /// Null when they hold none.</summary>
    public static MailThread? Seen(string? messageId, string? references, string? inReplyTo)
    {
        var own = In(messageId).FirstOrDefault();
        var before = In(references);
        if (before.Count == 0) before = [.. In(inReplyTo).Take(1)];
        return own is null && before.Count == 0 ? null : new(own, Short(before));
    }

    /// <summary>The place of an answer to this email; null when its own id is not known, for then there is nothing
    /// to name.</summary>
    public MailThread? Answer() => MessageId is null ? null : new(null, Short([.. Answers.Where(id => id != MessageId), MessageId]));

    private static List<string> In(string? header) =>
        [.. Ids().Matches(header ?? "").Select(m => m.Value).Where(id => id.Length <= Longest).Distinct()];

    private static List<string> Short(List<string> ids) => ids.Count <= Most ? ids : [ids[0], .. ids.TakeLast(Most - 1)];
}
