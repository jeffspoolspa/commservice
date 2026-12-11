namespace Domain.Sources;

/// <summary>A stretch of a provider's history to read: from, up to and not including to.</summary>
public readonly record struct Window(DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// One history we read from a provider (a line's texts, the call log), and how far we have read it.
/// <see cref="ReadThrough"/> moves only when a whole window was read; a window that failed is read again.
/// </summary>
public sealed record Source(string Key, TimeSpan Overlap, DateTimeOffset? ReadThrough = null,
    DateTimeOffset? LastRunAt = null, string? LastFailure = null)
{
    /// <summary>The texts of the line we send from.</summary>
    public const string Texts = "ringcentral:texts";
    /// <summary>The company call log.</summary>
    public const string Calls = "ringcentral:calls";

    /// <summary>The mailbox we read, inbox and sent.</summary>
    public const string Mailbox = "gmail:mailbox";
    /// <summary>The inbox the email provider keeps for us.</summary>
    public const string Inbox = "resend:inbox";

    /// <summary>How far back the first read goes (Carter, 2026-12-10: three months).</summary>
    public static readonly TimeSpan Backfill = TimeSpan.FromDays(90);

    /// <summary>The most history read in one go, so a long backfill saves its progress as it goes.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// Each read starts this far before where the last one ended, because a provider's history is not final when we
    /// read it: a text's delivery is reported minutes later, and a call is logged under the time it started only once
    /// it has ended. Reading the same record twice is harmless (one provider id, one communication).
    /// </summary>
    public static TimeSpan OverlapOf(string key) => key == Calls ? TimeSpan.FromHours(6) : TimeSpan.FromHours(1);

    public static Source New(string key) => new(key, OverlapOf(key));

    public Window Next(DateTimeOffset now)
    {
        var from = ReadThrough is { } through ? through - Overlap : now - Backfill;
        var to = from + MaxWindow < now ? from + MaxWindow : now;
        return new Window(from, to);
    }

    /// <summary>True when the window just read reached the present.</summary>
    public static bool CaughtUp(Window window, DateTimeOffset now) => window.To >= now;

    public Source Read(Window window, DateTimeOffset at) =>
        this with { ReadThrough = window.To, LastRunAt = at, LastFailure = null };

    public Source Failed(string why, DateTimeOffset at) => this with { LastRunAt = at, LastFailure = why };
}
