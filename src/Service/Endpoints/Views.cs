using Domain.Communications;
using SharedKernel;

namespace Service.Endpoints;

/// <summary>A refusal the caller can act on, as data.</summary>
public sealed record Refusal(string Code, string Message);

public sealed record ReferenceView(string Kind, string Id);

/// <summary>A communication as callers see it, without its body. <see cref="Failure"/> is our code for why it did not
/// go; it never repeats the recipient. Purpose, reason, actor and caller are null for what nobody asked us to send
/// (a text that came in, a call, a text typed in the carrier's own app). The call fields are null for anything else.</summary>
public record CommunicationView(
    Guid Id, Channel Channel, Direction Direction, Purpose? Purpose, Status Status, string From, string To,
    string? Subject, string Provider, string? ProviderId, string? Failure, string? Reason, string? Actor, string? Caller,
    IReadOnlyList<ReferenceView> References, DateTimeOffset OccurredAt, DateTimeOffset? SentAt,
    DateTimeOffset? DeliveredAt, int? DurationSeconds, string? CallResult, string? RecordingId, string? Ring,
    CallProgress? CallProgress, Guid? ThreadId)
{
    public static CommunicationView Of(Communication c)
    {
        var call = c.Content as CallContent;
        return new(c.Id, c.Channel, c.Direction, c.Purpose, c.Status, c.From, c.To, (c.Content as EmailContent)?.Subject,
            c.Provider, c.ProviderId, c.Failure?.Code, c.Origin?.Reason, c.Origin?.Actor, c.Origin?.Caller,
            [.. c.References.Select(r => new ReferenceView(r.Kind, r.Id))], c.OccurredAt, c.SentAt, c.DeliveredAt,
            call?.DurationSeconds, call?.Result, call?.RecordingId, call?.Ring, call?.Progress, c.ThreadId);
    }
}

/// <summary>A suppression in force. <see cref="Communication"/> is the id of the communication that made it.</summary>
public sealed record SuppressionView(string ContactPoint, Domain.Suppressions.Scope Scope, string Cause, DateTimeOffset At, Guid? Communication, string? Note)
{
    public static SuppressionView Of(Domain.Suppressions.Suppression s) => new(s.ContactPoint, s.Scope, s.Cause, s.At, s.Communication, s.Note);
}

/// <summary>How far one provider history has been read, and how its last read went.</summary>
public sealed record SourceView(string Key, DateTimeOffset? ReadThrough, DateTimeOffset? LastRunAt, string? LastFailure);

/// <summary>One communication whole: what was sent, and the provider's own words when it did not go.</summary>
public sealed record CommunicationRead(
    CommunicationView Communication, string? Html, string? Text, string? Body, IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc, string? ReplyTo, string? FromName, string? ProviderDetail, string? Transcript = null, string? TranscriptFailure = null,
    IReadOnlyList<TurnView>? Turns = null, string? TranscriptModel = null, DateTimeOffset? TranscribedAt = null,
    DigestView? Digest = null, string? DigestFailure = null)
{
    /// <summary>A call with what is held of its transcript and digest. Each turn says whose side its speaker is
    /// on, and the name, once the call has been digested.</summary>
    public static CommunicationRead Of(Communication c, Application.Abstractions.TranscriptHeld? transcript, Application.Abstractions.DigestHeld? digest)
    {
        var read = digest?.Digest;
        var who = read?.Speakers.GroupBy(s => s.Speaker).ToDictionary(g => g.Key, g => g.First());
        return Of(c) with
        {
            Transcript = transcript?.Text,
            TranscriptFailure = transcript?.Text is null ? transcript?.Failure : null,
            Turns = transcript?.Text is null ? null : transcript.Turns?.Select(t =>
                new TurnView(t.Speaker, who?.GetValueOrDefault(t.Speaker)?.Side, who?.GetValueOrDefault(t.Speaker)?.Name, t.Text, t.Start, t.End)).ToList(),
            TranscriptModel = transcript?.Text is null ? null : transcript.Model,
            TranscribedAt = transcript?.Text is null ? null : transcript.At,
            Digest = read is null ? null : new(read.Summary, read.Topics, read.Speakers, read.Reached, read.FollowUp, read.FollowUpNote, digest!.Model, digest.At),
            DigestFailure = read is null && transcript?.Text is not null ? digest?.Failure : null,
        };
    }

    public static CommunicationRead Of(Communication c)
    {
        var email = c.Content as EmailContent;
        return new(CommunicationView.Of(c), email?.Html, email?.Text, (c.Content as TextContent)?.Body,
            email?.Cc ?? [], email?.Bcc ?? [], email?.ReplyTo, email?.FromName, c.Failure?.Detail);
    }
}

public sealed record PageView(IReadOnlyList<CommunicationView> Communications, string? Next);

public static class Answers
{
    public static IResult Refused(Error error) => Results.Json(new Refusal(error.Code, error.Description), statusCode: error.Type switch
    {
        ErrorType.NotFound => 404,
        ErrorType.Conflict => error.Code == "idempotency_mismatch" ? 422 : 409,
        ErrorType.Problem or ErrorType.Validation => 400,
        _ => 502,
    });

    /// <summary>The answer to a send is always the communication. 200 when it went. 422 when it was refused, by us
    /// or by the provider. 503 when a repeat under the same key is the next move: the provider did not take it, or
    /// gave no answer we can trust (for a text that may have gone, the repeat answers the same and sends nothing).</summary>
    public static IResult OfSend(Result<Communication> result)
    {
        if (result.IsFailure) return Refused(result.Error);
        var sent = result.Value;
        return Results.Json(CommunicationView.Of(sent), statusCode: sent.Status switch
        {
            Status.Sent or Status.Delivered or Status.Answered or Status.Missed or Status.Voicemail => 200,
            Status.Failed when sent.Failure?.Code != Failure.ProviderNotTaken => 422,
            _ => 503,
        });
    }

    public static string Key(HttpContext http) => http.Request.Headers["Idempotency-Key"].ToString();
}

/// <summary>One turn of a call. Speaker is the transcriber's label, not a name; side and name are null until the
/// call is digested; start and end are seconds into the recording.</summary>
public sealed record TurnView(string Speaker, Side? Side, string? Name, string Text, double? Start, double? End);

/// <summary>What a reader made of a call's transcript, and with which model and when.</summary>
public sealed record DigestView(string Summary, IReadOnlyList<string> Topics, IReadOnlyList<SpeakerRead> Speakers, Reached Reached,
    bool FollowUp, string? FollowUpNote, string? Model, DateTimeOffset? At);

/// <summary>What a subscriber is sent: which notice, what happened, and the communication it is about.</summary>
public sealed record NoticeView(Guid Id, string Type, DateTimeOffset CreatedAt, CommunicationView Communication);

/// <summary>A webhook as its caller sees it. The secret is shown only in the answer that makes it.</summary>
public sealed record WebhookView(Guid Id, string Url, IReadOnlyList<string> Events, DateTimeOffset CreatedAt, string? Secret = null)
{
    public static WebhookView Of(Domain.Notices.Subscription s, bool withSecret = false) => new(s.Id, s.Url, s.Events, s.CreatedAt, withSecret ? s.Secret : null);
}

public sealed record AddWebhook(string? Url, IReadOnlyList<string>? Events);
