namespace Domain.Communications;

/// <summary>Accepted: the provider took the message and named it. Refused: it said no to this message. NotTaken: it
/// did not take the request at all, so nothing was sent. Unanswered: no answer we can trust; it may have gone.</summary>
public enum ProviderOutcome { Accepted, Refused, NotTaken, Unanswered }

public sealed record ProviderAnswer(ProviderOutcome Outcome, string? ProviderId = null, string? Detail = null)
{
    /// <summary>What an HTTP answer from a provider means. A null status is no answer at all. 401, 403, 408 and 429
    /// are the provider not taking the request (a key, a permission, a timeout, throttling), not a refusal of the
    /// message. A success that names no message is not a success we can stand on.</summary>
    public static ProviderAnswer Of(int? status, string? providerId, string? detail) => status switch
    {
        >= 200 and < 300 when !string.IsNullOrWhiteSpace(providerId) => new(ProviderOutcome.Accepted, providerId),
        >= 200 and < 300 => new(ProviderOutcome.Unanswered, null, detail),
        401 or 403 or 408 or 429 => new(ProviderOutcome.NotTaken, null, detail),
        >= 400 and < 500 => new(ProviderOutcome.Refused, null, detail),
        _ => new(ProviderOutcome.Unanswered, null, detail),
    };

    /// <summary>We never asked: the provider is not configured, or would not let us in.</summary>
    public static ProviderAnswer NotTaken(string detail) => new(ProviderOutcome.NotTaken, null, detail);
}
