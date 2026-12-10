using Domain.Communications;

namespace Domain.Suppressions;

/// <summary>What a suppression stops: marketing only, or everything.</summary>
public enum Scope { Marketing, All }

/// <summary>A contact point we must not send to. <see cref="Cause"/> is one of <see cref="Causes"/>;
/// <see cref="Communication"/> is the communication that made it, when one did.</summary>
public sealed record Suppression(
    string ContactPoint, Scope Scope, string Cause, DateTimeOffset At, Guid? Communication = null, string? Note = null);

public static class Causes
{
    /// <summary>The mail server said the address does not take mail.</summary>
    public const string Bounce = "bounce";
    /// <summary>The recipient marked our mail as spam.</summary>
    public const string Complaint = "complaint";
    /// <summary>The email provider refused the address from its own list.</summary>
    public const string ProviderList = "provider_list";
    /// <summary>The recipient texted STOP.</summary>
    public const string StopReply = "stop_reply";
    /// <summary>The recipient unsubscribed, as a caller tells us.</summary>
    public const string Unsubscribe = "unsubscribe";
    /// <summary>A person decided.</summary>
    public const string Manual = "manual";

    public static readonly IReadOnlyList<string> CallerMay = [Unsubscribe, Manual];
}

/// <summary>What a text reply asks about being texted.</summary>
public enum ReplyKeyword { None, Stop, Start }

public static class SuppressionRules
{
    /// <summary>A marketing unsubscribe never blocks a transactional send; a suppression of everything blocks both.</summary>
    public static bool Blocks(IEnumerable<Suppression> held, Purpose purpose) =>
        held.Any(s => s.Scope == Scope.All || purpose == Purpose.Marketing);

    /// <summary>
    /// What an email's fate says about its recipient. A hard bounce, a complaint and the provider's own refusal
    /// each stop everything to that address: the provider refuses it from then on whatever we think, and sending
    /// to it again costs the sending domain its standing. A soft bounce stops nothing.
    /// </summary>
    public static Suppression? Of(Communication email, EmailSeen seen) => seen.Event switch
    {
        EmailEvent.Bounced when seen.Permanent => new(email.To, Scope.All, Causes.Bounce, seen.At, email.Id),
        EmailEvent.Complained => new(email.To, Scope.All, Causes.Complaint, seen.At, email.Id),
        EmailEvent.Suppressed => new(email.To, Scope.All, Causes.ProviderList, seen.At, email.Id),
        _ => null,
    };

    /// <summary>A text that is only a carrier keyword, in any case, with or without a full stop.</summary>
    public static ReplyKeyword Keyword(string? body) => (body ?? "").Trim().TrimEnd('.', '!').ToUpperInvariant() switch
    {
        "STOP" or "STOPALL" or "UNSUBSCRIBE" or "CANCEL" or "END" or "QUIT" => ReplyKeyword.Stop,
        "START" or "UNSTOP" or "YES" => ReplyKeyword.Start,
        _ => ReplyKeyword.None,
    };

    /// <summary>The suppression a text that came in makes, if it is a STOP.</summary>
    public static Suppression? OfReply(Communication text) =>
        text is { Channel: Channel.Text, Direction: Direction.Inbound, Content: TextContent content } &&
        Keyword(content.Body) == ReplyKeyword.Stop
            ? new(text.From, Scope.All, Causes.StopReply, text.OccurredAt, text.Id) : null;

    /// <summary>True when a text that came in asks to be texted again.</summary>
    public static bool Lifts(Communication text) =>
        text is { Channel: Channel.Text, Direction: Direction.Inbound, Content: TextContent content } &&
        Keyword(content.Body) == ReplyKeyword.Start;
}
