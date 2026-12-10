using System.Net.Mail;
using SharedKernel;

namespace Domain.Contacts;

/// <summary>Why a contact point was refused. The text never repeats what was typed: a refused recipient is never
/// written into an error.</summary>
public static class ContactErrors
{
    public static readonly Error InvalidPhone =
        Error.Problem("invalid_phone_number", "the phone number is not a ten-digit North American number");

    public static readonly Error InvalidEmail =
        Error.Problem("invalid_email_address", "the email address is not an address");
}

/// <summary>A phone number in E.164. North American numbers only, ten digits or eleven with a leading 1; refused
/// rather than guessed at, because a wrong number is a message to a stranger.</summary>
public readonly record struct PhoneNumber
{
    public string Value { get; }

    private PhoneNumber(string value) => Value = value;

    public static Result<PhoneNumber> Parse(string? raw)
    {
        var text = raw ?? "";
        // Letters mean an extension or a word, not a number we can text.
        if (text.Any(char.IsLetter)) return Result.Failure<PhoneNumber>(ContactErrors.InvalidPhone);
        var digits = new string([.. text.Where(char.IsAsciiDigit)]);
        if (digits.Length == 11 && digits[0] == '1') digits = digits[1..];
        // An area code and an exchange never start with 0 or 1.
        if (digits.Length != 10 || digits[0] < '2' || digits[3] < '2')
            return Result.Failure<PhoneNumber>(ContactErrors.InvalidPhone);
        return Result.Success(new PhoneNumber("+1" + digits));
    }

    public override string ToString() => Value;
}

/// <summary>An email address, trimmed and lower-cased, so one person's address is one contact point.</summary>
public readonly record struct EmailAddress
{
    public string Value { get; }

    private EmailAddress(string value) => Value = value;

    public static Result<EmailAddress> Parse(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length is 0 or > 254 || !MailAddress.TryCreate(text, out var parsed) || parsed.Address != text ||
            !parsed.Host.Contains('.'))
            return Result.Failure<EmailAddress>(ContactErrors.InvalidEmail);
        return Result.Success(new EmailAddress(text.ToLowerInvariant()));
    }

    public override string ToString() => Value;
}
