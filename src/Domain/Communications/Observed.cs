using Domain.Contacts;

namespace Domain.Communications;

/// <summary>Where the carrier says a text stands. Received is an inbound text; the rest are ours.</summary>
public enum TextDelivery { Queued, Sent, Delivered, Failed, Received }

/// <summary>A text as the carrier's own record shows it, in our words. <see cref="ChangedAt"/> is when the carrier
/// last touched it: the nearest thing to a delivery time it gives.</summary>
public sealed record TextSeen(
    string ProviderId, Direction Direction, string? From, string? To, string Body, DateTimeOffset At,
    TextDelivery Delivery, DateTimeOffset? ChangedAt = null);

/// <summary>A finished call as the carrier's log shows it. <see cref="Result"/> is the carrier's own word.</summary>
public sealed record CallSeen(
    string ProviderId, Direction Direction, string? From, string? To, DateTimeOffset StartedAt, int DurationSeconds,
    string? Result, string? RecordingId = null);

/// <summary>One message as a mailbox holds it. <see cref="InSent"/> is true when the mailbox filed it as sent from
/// there. <see cref="To"/> is everyone it was addressed to, in order.</summary>
public sealed record MailSeen(
    string ProviderId, bool InSent, string? From, string? FromName, IReadOnlyList<string> To, IReadOnlyList<string> Cc,
    string Subject, string? Html, string? Text, DateTimeOffset At, MailThread? Thread = null);

/// <summary>What the email provider reports of an email after taking it.</summary>
public enum EmailEvent { Sent, Delivered, Delayed, Bounced, Complained, Failed, Suppressed }

/// <summary>One report about an email we sent. <see cref="Permanent"/> is a bounce the address will repeat (a hard
/// bounce). <see cref="Detail"/> is the provider's own words. <see cref="MessageId"/> is the id mail programs know the
/// email by, which the provider gives only once it has taken it.</summary>
public sealed record EmailSeen(string ProviderId, EmailEvent Event, DateTimeOffset At, bool Permanent = false, string? Detail = null,
    string? MessageId = null);

/// <summary>What was seen at a provider becomes a communication, or changes the one we already hold. Nobody asked us
/// for these, so they carry no origin and no purpose; a text we sent ourselves keeps both and only moves forward.</summary>
public static class Observed
{
    /// <summary>How long a text of ours is left alone after it goes. Our own record of it gets its provider id a
    /// moment after the carrier has it; a read in that moment would take it for a text nobody asked us to send and
    /// hold it twice. Reads overlap, so the next one finds it.</summary>
    public static readonly TimeSpan Settling = TimeSpan.FromMinutes(2);

    public static bool StillSettling(TextSeen seen, DateTimeOffset now) =>
        seen.Direction == Direction.Outbound && now - seen.At < Settling;

    public static Communication Text(Guid id, TextSeen seen) => new()
    {
        Id = id, Channel = Channel.Text, Direction = seen.Direction, Purpose = null,
        From = Party(seen.From), To = Party(seen.To), Content = new TextContent(seen.Body),
        Status = Of(seen.Delivery), Provider = Outbound.RingCentral, ProviderId = seen.ProviderId,
        Failure = seen.Delivery == TextDelivery.Failed ? new Failure(Failure.NotDelivered) : null,
        OccurredAt = seen.At, AttemptedAt = seen.At,
        SentAt = seen.Direction == Direction.Outbound && seen.Delivery != TextDelivery.Failed ? seen.At : null,
        DeliveredAt = seen.Delivery == TextDelivery.Delivered ? seen.ChangedAt ?? seen.At : null,
    };

    /// <summary>The held text as the carrier now reports it, or null when that changes nothing. A text only moves
    /// forward: taken, then delivered or not. What we recorded when we sent it (who asked, why, the body) stays.</summary>
    public static Communication? Text(Communication held, TextSeen seen)
    {
        var now = Of(seen.Delivery);
        if (Rank(now) <= Rank(held.Status)) return null;
        return now switch
        {
            Status.Delivered => held with { Status = now, DeliveredAt = seen.ChangedAt ?? seen.At, Failure = null },
            Status.Failed => held with { Status = now, Failure = new Failure(Failure.NotDelivered) },
            _ => held with { Status = now },
        };
    }

    /// <summary>
    /// The held email as the provider now reports it, or null when that changes nothing. Taken, then delivered or
    /// not; a bounce can follow a delivery (the server took it, then gave it back), nothing follows a bounce. A
    /// complaint is about the recipient, not the delivery: the email stays delivered.
    /// A report names the email, not which of its recipients it is about. When the email went to more than the one
    /// (a cc, a blind copy), only a delivery is taken from it: it reached at least one of them.
    /// </summary>
    public static Communication? Email(Communication held, EmailSeen seen)
    {
        if (seen.Event != EmailEvent.Delivered && !SoleRecipient(held)) return null;
        var now = seen.Event switch
        {
            EmailEvent.Delivered => Status.Delivered,
            EmailEvent.Bounced when seen.Permanent => Status.Failed,
            EmailEvent.Failed or EmailEvent.Suppressed => Status.Failed,
            EmailEvent.Sent => Status.Sent,
            _ => held.Status,
        };
        var rank = now == Status.Failed ? 3 : Rank(now);
        if (rank <= (held.Status == Status.Failed ? 3 : Rank(held.Status))) return null;
        return now switch
        {
            Status.Delivered => held with { Status = now, DeliveredAt = seen.At, SentAt = held.SentAt ?? seen.At, Failure = null },
            Status.Failed => held with { Status = now, Failure = new Failure(Failure.NotDelivered, seen.Detail) },
            _ => held with { Status = now, SentAt = held.SentAt ?? seen.At, Failure = null },
        };
    }

    /// <summary>True when the email went to its recipient and nobody else.</summary>
    public static bool SoleRecipient(Communication email) =>
        email.Content is EmailContent { Cc.Count: 0, Bcc.Count: 0 };

    /// <summary>
    /// A message found in a mailbox. It is ours going out when the mailbox filed it as sent, or when it is from one
    /// of our own addresses (the team's blind copy of something a system sent); anything else came in. The first
    /// address it was to is its recipient; the rest are copies.
    /// </summary>
    public static Communication Mail(Guid id, MailSeen seen, IReadOnlySet<string> ours, string provider = Outbound.Gmail)
    {
        var from = Address(seen.From);
        var to = seen.To.Select(Address).Where(a => a.Length > 0).Distinct().ToArray();
        var outbound = seen.InSent || ours.Contains(from);
        return new()
        {
            Id = id, ThreadId = id, Channel = Channel.Email, Direction = outbound ? Direction.Outbound : Direction.Inbound, Purpose = null,
            From = from, To = to.FirstOrDefault() ?? "",
            Content = new EmailContent(seen.Subject.Trim(), seen.Html ?? "", seen.Text,
                [.. to.Skip(1).Concat(seen.Cc.Select(Address)).Where(a => a.Length > 0 && a != to.FirstOrDefault()).Distinct()], [], null, Word(seen.FromName), seen.Thread),
            Status = outbound ? Status.Sent : Status.Received, Provider = provider, ProviderId = seen.ProviderId,
            OccurredAt = seen.At, AttemptedAt = seen.At, SentAt = outbound ? seen.At : null,
        };
    }

    /// <summary>How far apart our record of a send and the mailbox's copy of it can be.</summary>
    public static readonly TimeSpan CopyWithin = TimeSpan.FromMinutes(10);

    /// <summary>True when a mailbox message is the copy of an email this service sent: we already hold that email,
    /// so the copy is not a second communication. Same recipient, same subject, minutes apart.</summary>
    public static bool IsCopyOf(Communication sent, Communication mail) =>
        sent is { Channel: Channel.Email, Direction: Direction.Outbound, Origin: not null, Content: EmailContent ours } &&
        mail is { Channel: Channel.Email, Direction: Direction.Outbound, Content: EmailContent theirs } &&
        sent.To == mail.To && string.Equals(ours.Subject.Trim(), theirs.Subject, StringComparison.Ordinal) &&
        (mail.OccurredAt - sent.OccurredAt).Duration() <= CopyWithin;

    private static string Address(string? raw) =>
        EmailAddress.Parse(raw) is { IsSuccess: true } address ? address.Value.Value : (raw ?? "").Trim().ToLowerInvariant();

    public static Communication Call(Guid id, CallSeen seen) => new()
    {
        Id = id, Channel = Channel.Call, Direction = seen.Direction, Purpose = null,
        From = Party(seen.From), To = Party(seen.To),
        Content = new CallContent(Math.Max(0, seen.DurationSeconds), Word(seen.Result), Word(seen.RecordingId)),
        Status = OfCall(seen.Result), Provider = Outbound.RingCentral, ProviderId = seen.ProviderId,
        OccurredAt = seen.StartedAt, AttemptedAt = seen.StartedAt,
    };

    /// <summary>The held call as the log now shows it (a recording can arrive after the call), or null when nothing
    /// changed.</summary>
    public static Communication? Call(Communication held, CallSeen seen)
    {
        var fresh = Call(held.Id, seen);
        // The staff phone we rang first is ours to remember; the log does not carry it.
        // A call the log holds is over, so one whose progress we followed has ended.
        var was = held.Content as CallContent;
        var content = (CallContent)fresh.Content with { Ring = was?.Ring, Progress = was?.Progress is null ? null : CallProgress.Ended };
        return held.Status == fresh.Status && Equals(held.Content, content) ? null
            : held with { Status = fresh.Status, Content = content };
    }

    /// <summary>How long after we ask for a call its record can start in the carrier's log: the staff phone rings
    /// first, and somebody has to pick it up.</summary>
    public static readonly TimeSpan PlacedWithin = TimeSpan.FromMinutes(10);

    /// <summary>
    /// True when a call in the log is the one we placed: ours is still only Sent (nothing has said how it went),
    /// it went out to the same number, and the log's call started in the minutes after we asked. The carrier's id
    /// for the request is not the log's id for the call, so this is the only way to know them as one.
    /// </summary>
    public static bool IsPlaced(Communication placed, CallSeen seen) =>
        placed is { Channel: Channel.Call, Direction: Direction.Outbound, Status: Status.Sent, Origin: not null } &&
        seen.Direction == Direction.Outbound && placed.To == Party(seen.To) &&
        seen.StartedAt >= placed.OccurredAt.AddMinutes(-1) && seen.StartedAt <= placed.OccurredAt + PlacedWithin;

    /// <summary>The call we placed, as the log shows it went. It takes the log's id, so later reads find it by that.</summary>
    public static Communication Placed(Communication placed, CallSeen seen) =>
        (Call(placed, seen) ?? placed) with { ProviderId = seen.ProviderId };

    /// <summary>How a call went, from the carrier's word for how it ended. A word we do not know is a call nobody
    /// answered: Missed, with the word kept beside it.</summary>
    public static Status OfCall(string? result) => (result ?? "").Trim().ToLowerInvariant() switch
    {
        "accepted" or "call connected" or "answered" => Status.Answered,
        "voicemail" => Status.Voicemail,
        _ => Status.Missed,
    };

    private static Status Of(TextDelivery delivery) => delivery switch
    {
        TextDelivery.Received => Status.Received,
        TextDelivery.Delivered => Status.Delivered,
        TextDelivery.Failed => Status.Failed,
        _ => Status.Sent,
    };

    /// <summary>Requested, Unconfirmed: we do not know it went. Sent: the carrier has it. Then it ends one way.</summary>
    private static int Rank(Status status) => status switch
    {
        Status.Requested or Status.Unconfirmed => 0,
        Status.Sent => 1,
        _ => 2,
    };

    /// <summary>A phone number normalized; anything else (an extension, a withheld number) as the carrier gave it.</summary>
    private static string Party(string? raw) =>
        PhoneNumber.Parse(raw) is { IsSuccess: true } number ? number.Value.Value : (raw ?? "").Trim();

    private static string? Word(string? word) => string.IsNullOrWhiteSpace(word) ? null : word.Trim();
}
