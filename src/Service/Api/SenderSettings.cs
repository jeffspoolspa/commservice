using Domain.Contacts;
using Domain.Senders;

namespace Service.Api;

/// <summary>Who we send as, as configuration gives it. Read once at start: a sender that is set but is not an
/// address stops the host, rather than sending under it. One that is not set leaves that kind of send refused.</summary>
public sealed class SenderSettings
{
    public const string Section = "Senders";

    public EmailSenderSettings? Transactional { get; set; }
    public EmailSenderSettings? Marketing { get; set; }
    public string? TextLine { get; set; }
    /// <summary>The staff phone a placed call rings first when the caller names none.</summary>
    public string? RingFirst { get; set; }

    public SenderBook Book()
    {
        return new SenderBook(Email(Transactional, nameof(Transactional)), Email(Marketing, nameof(Marketing)),
            Phone(TextLine, "Senders:TextLine"), Phone(RingFirst, "Senders:RingFirst"));
    }

    private static string? Phone(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parsed = PhoneNumber.Parse(value);
        return parsed.IsSuccess ? parsed.Value.Value : throw new InvalidOperationException($"{key} is not a phone number");
    }

    private static EmailSender? Email(EmailSenderSettings? settings, string name)
    {
        if (string.IsNullOrWhiteSpace(settings?.Address)) return null;
        return new EmailSender(Address(settings.Address, $"Senders:{name}:Address"),
            string.IsNullOrWhiteSpace(settings.Name) ? null : settings.Name.Trim(),
            string.IsNullOrWhiteSpace(settings.ReplyTo) ? null : Address(settings.ReplyTo, $"Senders:{name}:ReplyTo"),
            [.. (settings.Bcc ?? []).Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => Address(b, $"Senders:{name}:Bcc"))]);
    }

    private static string Address(string value, string key)
    {
        var parsed = EmailAddress.Parse(value);
        return parsed.IsSuccess ? parsed.Value.Value : throw new InvalidOperationException($"{key} is not an email address");
    }
}

public sealed class EmailSenderSettings
{
    public string? Address { get; set; }
    public string? Name { get; set; }
    public string? ReplyTo { get; set; }
    public string[]? Bcc { get; set; }
}
