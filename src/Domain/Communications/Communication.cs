using Domain.Contacts;
using Domain.Senders;
using SharedKernel;

namespace Domain.Communications;

public enum Channel { Email, Text, Call }

public enum Direction { Inbound, Outbound }

/// <summary>Why we are sending. It picks the sender, and which suppressions apply: a marketing unsubscribe
/// never blocks a transactional send.</summary>
public enum Purpose { Transactional, Marketing }

/// <summary>How it went. Of what we send: Requested (recorded, no answer yet), Sent (the provider took it), Delivered
/// (the provider says it arrived), Failed (it did not go), Unconfirmed (the provider gave no answer we can trust; it
/// may have gone). Of what reaches us: Received. Of a call, either way: Answered, Missed, or Voicemail.</summary>
public enum Status { Requested, Sent, Delivered, Failed, Unconfirmed, Received, Answered, Missed, Voicemail }

/// <summary>A caller's own tag on a send: what the message is about, in the caller's terms. Stored and filtered by,
/// never interpreted.</summary>
public sealed record Reference
{
    public string Kind { get; }
    public string Id { get; }

    private Reference(string kind, string id) => (Kind, Id) = (kind, id);

    public static readonly Error Invalid = Error.Problem("invalid_reference",
        "a reference is a kind (lower-case letters, digits and underscores, at most 40) and an id (at most 200)");

    public static Result<Reference> Of(string? kind, string? id)
    {
        kind = kind?.Trim() ?? "";
        id = id?.Trim() ?? "";
        var kindOk = kind.Length is > 0 and <= 40 && kind.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
        return kindOk && id.Length is > 0 and <= 200
            ? Result.Success(new Reference(kind, id))
            : Result.Failure<Reference>(Invalid);
    }

    public override string ToString() => $"{Kind}:{Id}";
}

public abstract record Content;

public sealed record EmailContent(
    string Subject, string Html, string? Text, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc, string? ReplyTo,
    string? FromName, MailThread? Thread = null) : Content;

public sealed record TextContent(string Body) : Content;

/// <summary>A call: how long it lasted, the carrier's own word for how it ended, and its recording when there is
/// one. <see cref="Ring"/> is the staff phone rung first, for a call we placed.</summary>
public sealed record CallContent(int DurationSeconds, string? Result, string? RecordingId, string? Ring = null,
    CallProgress? Progress = null) : Content;

/// <summary>How far a call we placed has got, as the carrier says while the call is going on: it rings the phone
/// we asked it to ring first, then the one we are calling, the two are connected, and it is over. It only moves
/// forward. How the call went (answered, missed) is the carrier's log's to say, once it is over.</summary>
public enum CallProgress { RingingFirst, RingingTo, Connected, Ended }

/// <summary>Who asked for a send and under which key. The key makes a repeated request one communication.</summary>
public sealed record Origin(string Caller, string Key, string BodyHash, string Actor, string? Reason);

/// <summary>Why a communication did not go. <see cref="Code"/> is ours and safe to show anyone;
/// <see cref="Detail"/> is the provider's own words, kept in the ledger and never put in an error text.</summary>
public sealed record Failure(string Code, string? Detail = null)
{
    public const string InvalidPhone = "invalid_phone_number";
    public const string InvalidEmail = "invalid_email_address";
    public const string SenderNotConfigured = "sender_not_configured";
    /// <summary>The recipient is suppressed for this purpose; no provider was asked.</summary>
    public const string Suppressed = "suppressed";
    /// <summary>The provider said no to this message.</summary>
    public const string ProviderRefused = "provider_refused";
    /// <summary>The carrier took it and later reported it could not deliver it.</summary>
    public const string NotDelivered = "not_delivered";
    /// <summary>The provider did not take the request at all (a key, a permission, throttling): nothing was sent.</summary>
    public const string ProviderNotTaken = "provider_not_taken";
    /// <summary>The provider gave no answer we can trust: the message may have gone.</summary>
    public const string ProviderUnanswered = "provider_unanswered";
}

/// <summary>One email, text or call: the fact as it happened. Made by a send a caller asked for, or seen at a
/// provider (<see cref="Observed"/>).</summary>
public sealed record Communication
{
    public required Guid Id { get; init; }
    public required Channel Channel { get; init; }
    public required Direction Direction { get; init; }
    /// <summary>Why we sent it. Null for what nobody asked us to send.</summary>
    public required Purpose? Purpose { get; init; }
    /// <summary>The sender's address or line; empty when none was configured.</summary>
    public required string From { get; init; }
    /// <summary>The recipient, normalized; as it was given when it could not be.</summary>
    public required string To { get; init; }
    public required Content Content { get; init; }
    public required Status Status { get; init; }
    public required string Provider { get; init; }
    public string? ProviderId { get; init; }
    public Failure? Failure { get; init; }
    /// <summary>Who asked us to send it. Null for what nobody asked us for: it was seen at the provider.</summary>
    public Origin? Origin { get; init; }
    public IReadOnlyList<Reference> References { get; init; } = [];
    /// <summary>The thread an email is in: the id of the first email of it. Emails that answer one another share it.
    /// Null for a text or a call.</summary>
    public Guid? ThreadId { get; init; }
    /// <summary>When it happened: when a send was asked for, when a text arrived, when a call started.</summary>
    public required DateTimeOffset OccurredAt { get; init; }
    /// <summary>When the provider was last asked. A Requested communication is in flight from this moment.</summary>
    public required DateTimeOffset AttemptedAt { get; init; }
    public DateTimeOffset? SentAt { get; init; }
    public DateTimeOffset? DeliveredAt { get; init; }

    /// <summary>The provider answered, or failed to: what the communication now is.</summary>
    public Communication Settled(ProviderAnswer answer, DateTimeOffset at)
    {
        Require(Status.Requested);
        return answer.Outcome switch
        {
            ProviderOutcome.Accepted => this with { Status = Status.Sent, ProviderId = answer.ProviderId, SentAt = at, Failure = null },
            ProviderOutcome.Refused => this with { Status = Status.Failed, Failure = new(Failure.ProviderRefused, answer.Detail) },
            ProviderOutcome.NotTaken => this with { Status = Status.Failed, Failure = new(Failure.ProviderNotTaken, answer.Detail) },
            _ => this with { Status = Status.Unconfirmed, Failure = new(Failure.ProviderUnanswered, answer.Detail) },
        };
    }

    /// <summary>Its recipient is suppressed for its purpose: refused before any provider is asked.</summary>
    public Communication Suppressed()
    {
        Require(Status.Requested);
        return this with { Status = Status.Failed, Failure = new(Failure.Suppressed) };
    }

    /// <summary>Asked of the provider again, under the same key (<see cref="Sends.Of"/> says when that is safe).</summary>
    public Communication Restarted(DateTimeOffset at) =>
        this with { Status = Status.Requested, AttemptedAt = at, Failure = null };

    /// <summary>The call we placed, moved on to where the carrier says it has got; null when that is no news.
    /// Only a call still Sent moves: once the log has said how it went, that stands. It never moves back.
    /// <paramref name="word"/> is the carrier's word for an end, kept until the log gives its own.</summary>
    public Communication? Progressed(CallProgress to, string? word)
    {
        if (Channel != Channel.Call || Direction != Direction.Outbound || Status != Status.Sent || Content is not CallContent call) return null;
        if (call.Progress is { } at && to <= at) return null;
        return this with { Content = call with { Progress = to, Result = to == CallProgress.Ended ? word ?? call.Result : call.Result } };
    }

    /// <summary>The email with its own id among mail programs, now that the provider has said it; null when that is no
    /// news. The first id said stands.</summary>
    public Communication? Named(string? messageId)
    {
        if (messageId is null || Content is not EmailContent { Thread: var thread } email || thread?.MessageId is not null) return null;
        return this with { Content = email with { Thread = new(messageId, thread?.Answers ?? []) } };
    }

    /// <summary>In flight too long for an answer to be coming, and not safe to ask again.</summary>
    public Communication Abandoned()
    {
        Require(Status.Requested);
        return this with { Status = Status.Unconfirmed, Failure = new(Failure.ProviderUnanswered, "no answer came before the request was lost") };
    }

    private void Require(Status status)
    {
        if (Status != status) throw new InvalidOperationException($"communication {Id} is {Status}, not {status}");
    }
}

/// <summary>How an outbound communication starts: Requested when it can go, already Failed when it cannot (no sender,
/// a recipient that is not one). A refused send is still a communication, so the caller can name it.</summary>
public static class Outbound
{
    public const string Resend = "resend";
    public const string RingCentral = "ringcentral";
    /// <summary>A mailbox we read. Nothing is sent through it.</summary>
    public const string Gmail = "gmail";
    /// <summary>An inbox the email provider keeps for us, which we read.</summary>
    public const string ResendInbox = "resend-inbox";

    public static Communication Text(Guid id, Origin origin, Purpose purpose, SenderBook senders, string? to,
        string body, IReadOnlyList<Reference> references, DateTimeOffset now)
    {
        var number = PhoneNumber.Parse(to);
        var start = new Communication
        {
            Id = id, Channel = Channel.Text, Direction = Direction.Outbound, Purpose = purpose,
            From = senders.TextLine ?? "", To = number.IsSuccess ? number.Value.Value : (to ?? "").Trim(),
            Content = new TextContent(body), Status = Status.Requested, Provider = RingCentral, Origin = origin,
            References = references, OccurredAt = now, AttemptedAt = now,
        };
        return number.IsFailure ? Refused(start, Failure.InvalidPhone)
            : senders.TextLine is null ? Refused(start, Failure.SenderNotConfigured)
            : start;
    }

    public static Communication Email(Guid id, Origin origin, Purpose purpose, SenderBook senders, string? to,
        string subject, string html, string? text, IReadOnlyList<EmailAddress> cc, IReadOnlyList<Reference> references,
        DateTimeOffset now, MailThread? thread = null, Guid? threadId = null)
    {
        var address = EmailAddress.Parse(to);
        var sender = senders.EmailFor(purpose);
        var copies = cc.Select(c => c.Value).Distinct().ToArray();
        // The team's blind copy, unless they are already on the message: nobody gets it twice.
        var blind = address.IsFailure || sender is null ? [] : sender.Bcc
            .Select(b => b.Trim().ToLowerInvariant())
            .Where(b => b != address.Value.Value && !copies.Contains(b))
            .Distinct().ToArray();
        var start = new Communication
        {
            Id = id, ThreadId = threadId ?? id, Channel = Channel.Email, Direction = Direction.Outbound, Purpose = purpose,
            From = sender?.Address ?? "", To = address.IsSuccess ? address.Value.Value : (to ?? "").Trim(),
            Content = new EmailContent(subject, html, text, copies, blind, sender?.ReplyTo, sender?.Name, thread),
            Status = Status.Requested, Provider = Resend, Origin = origin, References = references,
            OccurredAt = now, AttemptedAt = now,
        };
        return address.IsFailure ? Refused(start, Failure.InvalidEmail)
            : sender is null ? Refused(start, Failure.SenderNotConfigured)
            : start;
    }

    /// <summary>
    /// A call we place: the carrier rings the staff phone first, then connects the customer, who sees our line.
    /// Sent means the carrier is ringing; how the call went (answered, missed) comes from the call log afterwards.
    /// </summary>
    public static Communication Call(Guid id, Origin origin, Purpose purpose, SenderBook senders, string? to,
        string? ring, IReadOnlyList<Reference> references, DateTimeOffset now)
    {
        var number = PhoneNumber.Parse(to);
        // The caller's own choice of phone, else the default; a choice that is not a number is not replaced by the default.
        var first = string.IsNullOrWhiteSpace(ring) ? Result.Success<string?>(senders.RingFirst)
            : PhoneNumber.Parse(ring) is { IsSuccess: true } named ? Result.Success<string?>(named.Value.Value)
            : Result.Failure<string?>(PhoneNumber.Parse(ring).Error);
        var start = new Communication
        {
            Id = id, Channel = Channel.Call, Direction = Direction.Outbound, Purpose = purpose,
            From = senders.TextLine ?? "", To = number.IsSuccess ? number.Value.Value : (to ?? "").Trim(),
            Content = new CallContent(0, null, null, first.IsSuccess ? first.Value : null),
            Status = Status.Requested, Provider = RingCentral, Origin = origin, References = references,
            OccurredAt = now, AttemptedAt = now,
        };
        return number.IsFailure || first.IsFailure ? Refused(start, Failure.InvalidPhone)
            : senders.TextLine is null || first.Value is null ? Refused(start, Failure.SenderNotConfigured)
            : start;
    }

    private static Communication Refused(Communication start, string code) =>
        start with { Status = Status.Failed, Failure = new(code) };
}
