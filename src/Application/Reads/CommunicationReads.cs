using Application.Abstractions;
using Domain.Communications;
using Domain.Contacts;
using SharedKernel;

namespace Application.Reads;

/// <summary>What a caller asks to see: communications with a phone number or an email address, or tagged with one of
/// its references, or in one thread. At least one of the four, so nobody pages through everything by accident.</summary>
public sealed record SearchAsk(
    string? Phone, string? Email, string? Reference, Channel? Channel, Direction? Direction, DateTimeOffset? Since,
    DateTimeOffset? Until, string? Cursor, int? Limit, Guid? Thread = null);

public sealed class CommunicationReads(ILedger ledger)
{
    public const int MaxPage = 200;

    public async Task<Result<Communication>> One(Guid id, CancellationToken ct) =>
        await ledger.Find(id, ct) is { } found ? found : Result.Failure<Communication>(Errors.NotFound);

    public async Task<Result<CommunicationPage>> Search(SearchAsk ask, CancellationToken ct)
    {
        if (ask.Phone is not null && ask.Email is not null)
            return Result.Failure<CommunicationPage>(Errors.Invalid("ask by phone or by email, not both"));

        string? contactPoint = null;
        if (ask.Phone is not null)
        {
            var phone = PhoneNumber.Parse(ask.Phone);
            if (phone.IsFailure) return Result.Failure<CommunicationPage>(phone.Error);
            contactPoint = phone.Value.Value;
        }
        if (ask.Email is not null)
        {
            var email = EmailAddress.Parse(ask.Email);
            if (email.IsFailure) return Result.Failure<CommunicationPage>(email.Error);
            contactPoint = email.Value.Value;
        }

        Reference? reference = null;
        if (ask.Reference is not null)
        {
            // "kind:id"; the id may itself hold colons.
            var split = ask.Reference.IndexOf(':');
            var parsed = split < 0 ? Result.Failure<Reference>(Reference.Invalid)
                : Reference.Of(ask.Reference[..split], ask.Reference[(split + 1)..]);
            if (parsed.IsFailure) return Result.Failure<CommunicationPage>(parsed.Error);
            reference = parsed.Value;
        }

        if (contactPoint is null && reference is null && ask.Thread is null)
            return Result.Failure<CommunicationPage>(Errors.Invalid("ask by phone, email, reference or thread"));

        var limit = Math.Clamp(ask.Limit ?? 50, 1, MaxPage);
        return await ledger.Search(new CommunicationQuery(contactPoint, reference, ask.Channel, ask.Direction,
            ask.Since?.ToUniversalTime(), ask.Until?.ToUniversalTime(), ask.Cursor, limit, ask.Thread), ct);
    }
}
