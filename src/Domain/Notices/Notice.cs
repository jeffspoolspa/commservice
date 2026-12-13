using Domain.Communications;

namespace Domain.Notices;

/// <summary>What we tell a subscriber the moment something happens to a communication. A notice names the
/// communication and what happened; the subscriber reads the rest from the API.</summary>
public static class Notice
{
    /// <summary>Something came in: a text, an email, a call to us.</summary>
    public const string Received = "communication.received";
    /// <summary>Something of ours that nobody asked this service to send was found at a provider (a text typed in
    /// the carrier's app, a call a desk placed, mail sent from the mailbox).</summary>
    public const string Recorded = "communication.recorded";
    /// <summary>A communication's status moved: delivered, failed, answered, missed. Or a call we placed got further.</summary>
    public const string Updated = "communication.updated";
    public const string Transcribed = "call.transcribed";
    public const string Digested = "call.digested";

    public static readonly IReadOnlyList<string> Types = [Received, Recorded, Updated, Transcribed, Digested];

    /// <summary>Nothing is said about a communication older than this: reading three months of history back in
    /// must not ring every subscriber three months of times.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromHours(24);

    /// <summary>What to say when a communication is first held (<paramref name="was"/> null) or replaced; null
    /// when there is nothing to say. The move out of Requested is not said: the caller who asked is being
    /// answered directly.</summary>
    public static string? Of(Communication? was, Communication now, DateTimeOffset at)
    {
        if (at - now.OccurredAt > Fresh) return null;
        if (was is null) return now.Status == Status.Requested ? null : now.Direction == Direction.Inbound ? Received : Recorded;
        if (was.Status == Status.Requested) return null;
        // A call we placed is also told of as it moves on: ringing, connected, ended.
        return was.Status != now.Status || (was.Content as CallContent)?.Progress != (now.Content as CallContent)?.Progress ? Updated : null;
    }

    /// <summary>What to say when a call gained its transcript or digest; null when the call is old.</summary>
    public static string? OfCall(string type, DateTimeOffset occurredAt, DateTimeOffset at) => at - occurredAt > Fresh ? null : type;

    /// <summary>How long to wait after a delivery that failed for the <paramref name="attempts"/>-th time; null
    /// when it is given up.</summary>
    public static TimeSpan? Wait(int attempts) => attempts switch
    {
        1 => TimeSpan.FromSeconds(5),
        2 => TimeSpan.FromSeconds(30),
        3 => TimeSpan.FromMinutes(2),
        4 => TimeSpan.FromMinutes(10),
        5 => TimeSpan.FromHours(1),
        6 => TimeSpan.FromHours(6),
        7 => TimeSpan.FromHours(24),
        _ => null,
    };
}

/// <summary>A caller's standing ask to be told: where, and of what. No event named means every event. The secret
/// signs each notice so the receiver knows it is ours.</summary>
public sealed record Subscription(Guid Id, string Caller, string Url, IReadOnlyList<string> Events, string Secret, DateTimeOffset CreatedAt)
{
    public bool Wants(string type) => Events.Count == 0 || Events.Contains(type);

    /// <summary>Why this cannot be subscribed, or null when it can. Notices go to a public https address by name:
    /// never to an address on our own network.</summary>
    public static string? Problem(string? url, IReadOnlyList<string>? events, bool insecure = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || url!.Length > 2000) return "url must be an absolute https address";
        if (!insecure)
        {
            if (uri.Scheme != Uri.UriSchemeHttps) return "url must be an absolute https address";
            if (uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
                return "url must name a public host";
        }
        else if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return "url must be an http or https address";
        return events?.FirstOrDefault(e => !Notice.Types.Contains(e)) is { } unknown ? $"unknown event '{unknown}': one of {string.Join(", ", Notice.Types)}" : null;
    }
}
