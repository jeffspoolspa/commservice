using Application.Abstractions;
using Domain.Contacts;
using Domain.Suppressions;
using SharedKernel;

namespace Application.Suppressing;

public sealed record Suppress(string? Phone, string? Email, Scope? Scope, string? Cause = null, string? Note = null);

/// <summary>Suppressions as callers see and set them: an unsubscribe a caller took, or a person's decision.</summary>
public sealed class SuppressionBook(ISuppressions suppressions, TimeProvider clock)
{
    public async Task<Result<IReadOnlyList<Suppression>>> For(string? phone, string? email, CancellationToken ct)
    {
        var point = Point(phone, email);
        if (point.IsFailure) return Result.Failure<IReadOnlyList<Suppression>>(point.Error);
        return Result.Success(await suppressions.Active(point.Value, ct));
    }

    public async Task<Result<Suppression>> Add(Suppress ask, CancellationToken ct)
    {
        var point = Point(ask.Phone, ask.Email);
        if (point.IsFailure) return Result.Failure<Suppression>(point.Error);
        if (ask.Scope is not { } scope) return Result.Failure<Suppression>(Errors.Invalid("scope is required: marketing or all"));
        var cause = string.IsNullOrWhiteSpace(ask.Cause) ? Causes.Manual : ask.Cause.Trim().ToLowerInvariant();
        if (!Causes.CallerMay.Contains(cause)) return Result.Failure<Suppression>(Errors.Invalid("cause is unsubscribe or manual"));
        if (ask.Note is { Length: > 500 }) return Result.Failure<Suppression>(Errors.Invalid("note is at most 500 characters"));

        var suppression = new Suppression(point.Value, scope, cause, clock.GetUtcNow(), null, string.IsNullOrWhiteSpace(ask.Note) ? null : ask.Note.Trim());
        if (await suppressions.Add(suppression, ct)) return suppression;
        // Already in force: the answer is the one that stands.
        return (await suppressions.Active(point.Value, ct)).First(s => s.Scope == scope);
    }

    public async Task<Result<int>> Lift(string? phone, string? email, CancellationToken ct)
    {
        var point = Point(phone, email);
        return point.IsFailure ? Result.Failure<int>(point.Error) : await suppressions.Lift(point.Value, clock.GetUtcNow(), ct);
    }

    private static Result<string> Point(string? phone, string? email)
    {
        if (phone is null == email is null) return Result.Failure<string>(Errors.ContactPointRequired);
        if (phone is not null)
            return PhoneNumber.Parse(phone) is { IsSuccess: true } number ? number.Value.Value : Result.Failure<string>(PhoneNumber.Parse(phone).Error);
        return EmailAddress.Parse(email) is { IsSuccess: true } address ? address.Value.Value : Result.Failure<string>(EmailAddress.Parse(email).Error);
    }
}
