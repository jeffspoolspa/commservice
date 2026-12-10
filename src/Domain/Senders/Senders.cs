using Domain.Communications;

namespace Domain.Senders;

/// <summary>The identity an email goes as: the from-address and its name, where replies go, and who is copied blind
/// on every send (the team's own copy).</summary>
public sealed record EmailSender(string Address, string? Name, string? ReplyTo, IReadOnlyList<string> Bcc);

/// <summary>Who we send as. An email's sender follows from its purpose; every text goes from the one line, and a
/// call we place shows that line to the customer. <see cref="RingFirst"/> is the staff phone a placed call rings
/// before it connects the customer, when the caller names none. A sender that is not set is a send refused, never
/// a guess.</summary>
public sealed record SenderBook(EmailSender? Transactional, EmailSender? Marketing, string? TextLine, string? RingFirst = null)
{
    public EmailSender? EmailFor(Purpose purpose) => purpose == Purpose.Marketing ? Marketing : Transactional;
}
