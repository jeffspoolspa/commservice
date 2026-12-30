using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Application.Abstractions;
using Domain.Communications;
using Domain.Contacts;
using Domain.Senders;
using Domain.Suppressions;
using Microsoft.Extensions.Logging;
using SharedKernel;

namespace Application.Sending;

public sealed record ReferenceAsk(string? Kind, string? Id);

public sealed record SendText(
    string? To, string? Body, Purpose? Purpose, string? Reason = null, string? Actor = null,
    IReadOnlyList<ReferenceAsk>? References = null);

public sealed record PlaceCall(
    string? To, Purpose? Purpose, string? Ring = null, string? Reason = null, string? Actor = null,
    IReadOnlyList<ReferenceAsk>? References = null);

public sealed record SendEmail(
    string? To, string? Subject, string? Html, Purpose? Purpose, string? Text = null, IReadOnlyList<string>? Cc = null,
    string? Reason = null, string? Actor = null, IReadOnlyList<ReferenceAsk>? References = null,
    // Left out of the hash when absent, so a send recorded before this existed is still the same send on a repeat.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? InReplyTo = null);

/// <summary>
/// Every send runs through here: recorded under the caller's key before any provider is asked, answered from the
/// record on a repeat, asked again only when the Domain says that is safe (<see cref="Sends.Of"/>). The answer is
/// always the communication, whether it went or not; a Result failure means nothing was recorded.
/// </summary>
public sealed class Sender(ILedger ledger, ISuppressions suppressions, IEmailSender emails, ITextCarrier texts, ICallCarrier calls, SenderBook senders,
    TimeProvider clock, ILogger<Sender> log)
{
    public async Task<Result<Communication>> Text(string caller, string key, SendText ask, CancellationToken ct)
    {
        if (BadKey(key)) return Result.Failure<Communication>(Errors.KeyRequired);
        if (string.IsNullOrWhiteSpace(ask.Body)) return Result.Failure<Communication>(Errors.Invalid("body is required"));
        if (ask.Purpose is not { } purpose) return Result.Failure<Communication>(Errors.PurposeRequired);
        var references = References(ask.References);
        if (references.IsFailure) return Result.Failure<Communication>(references.Error);

        var now = clock.GetUtcNow();
        var origin = new Origin(caller, key, Hash("text", ask), Actor(ask.Actor, caller), ask.Reason);
        var fresh = Outbound.Text(Guid.CreateVersion7(now), origin, purpose, senders, ask.To, ask.Body,
            references.Value, now);
        return await Run(fresh, text => texts.Send(text, ct), ct);
    }

    public async Task<Result<Communication>> Call(string caller, string key, PlaceCall ask, CancellationToken ct)
    {
        if (BadKey(key)) return Result.Failure<Communication>(Errors.KeyRequired);
        if (ask.Purpose is not { } purpose) return Result.Failure<Communication>(Errors.PurposeRequired);
        var references = References(ask.References);
        if (references.IsFailure) return Result.Failure<Communication>(references.Error);

        var now = clock.GetUtcNow();
        var origin = new Origin(caller, key, Hash("call", ask), Actor(ask.Actor, caller), ask.Reason);
        var fresh = Outbound.Call(Guid.CreateVersion7(now), origin, purpose, senders, ask.To, ask.Ring, references.Value, now);
        return await Run(fresh, call => calls.Place(call, ct), ct);
    }

    public async Task<Result<Communication>> Email(string caller, string key, SendEmail ask, CancellationToken ct)
    {
        if (BadKey(key)) return Result.Failure<Communication>(Errors.KeyRequired);
        if (string.IsNullOrWhiteSpace(ask.Subject)) return Result.Failure<Communication>(Errors.Invalid("subject is required"));
        if (string.IsNullOrWhiteSpace(ask.Html)) return Result.Failure<Communication>(Errors.Invalid("html is required"));
        if (ask.Purpose is not { } purpose) return Result.Failure<Communication>(Errors.PurposeRequired);
        var references = References(ask.References);
        if (references.IsFailure) return Result.Failure<Communication>(references.Error);
        var cc = new List<EmailAddress>();
        foreach (var copy in ask.Cc ?? [])
        {
            var address = EmailAddress.Parse(copy);
            if (address.IsFailure) return Result.Failure<Communication>(Errors.Invalid("a cc address is not an address"));
            cc.Add(address.Value);
        }
        MailThread? thread = null;
        Guid? threadId = null;
        if (ask.InReplyTo is { } answered)
        {
            var held = await ledger.Find(answered, ct);
            if (held?.Content is not EmailContent email)
                return Result.Failure<Communication>(Errors.Invalid("inReplyTo is not the id of an email"));
            thread = email.Thread?.Answer();
            threadId = held.ThreadId;
        }

        var now = clock.GetUtcNow();
        var origin = new Origin(caller, key, Hash("email", ask), Actor(ask.Actor, caller), ask.Reason);
        var fresh = Outbound.Email(Guid.CreateVersion7(now), origin, purpose, senders, ask.To, ask.Subject,
            ask.Html, ask.Text, cc, references.Value, now, thread, threadId);
        return await Run(fresh, email => emails.Send(email, Sends.ProviderKey(caller, key), ct), ct);
    }

    private async Task<Result<Communication>> Run(Communication fresh, Func<Communication, Task<ProviderAnswer>> send,
        CancellationToken ct)
    {
        var current = fresh;
        if (await ledger.Begin(fresh, ct) is { } held)
        {
            var now = clock.GetUtcNow();
            switch (Sends.Of(held, fresh.Origin!.BodyHash, now))
            {
                case Replay.Mismatch: return Result.Failure<Communication>(Errors.KeyReused);
                case Replay.InProgress: return Result.Failure<Communication>(Errors.InProgress);
                case Replay.Answer: return held;
                case Replay.Abandon:
                    var abandoned = held.Abandoned();
                    return await ledger.Swap(held, abandoned, ct) ? abandoned : Result.Failure<Communication>(Errors.InProgress);
                case Replay.RunAgain:
                    current = held.Restarted(now);
                    // Two repeats at once: only the one that moves the record asks the provider.
                    if (!await ledger.Swap(held, current, ct)) return Result.Failure<Communication>(Errors.InProgress);
                    break;
            }
        }
        // Refused before any provider was asked (no sender, a recipient that is not one).
        if (current.Status != Status.Requested) return current;

        // Suppressed for this purpose: refused and recorded, and no provider is asked.
        if (SuppressionRules.Blocks(await suppressions.Active(current.To, ct), current.Purpose!.Value))
        {
            var refused = current.Suppressed();
            await ledger.Swap(current, refused, CancellationToken.None);
            log.LogInformation("communication {Communication} {Channel} by {Caller} is refused: suppressed",
                refused.Id, refused.Channel, refused.Origin?.Caller);
            return refused;
        }

        ProviderAnswer answer;
        try { answer = await send(current); }
        catch (Exception failed) when (failed is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Whether it reached the provider is not known here.
            log.LogError("communication {Communication} got no answer from {Provider}: {Failure}",
                current.Id, current.Provider, failed.GetType().Name);
            answer = new ProviderAnswer(ProviderOutcome.Unanswered, null, failed.Message);
        }

        var settled = current.Settled(answer, clock.GetUtcNow());
        // The request may be gone by now; the record of what the provider said must still be written.
        await ledger.Swap(current, settled, CancellationToken.None);
        log.LogInformation("communication {Communication} {Channel} by {Caller} is {Status} {Failure}",
            settled.Id, settled.Channel, settled.Origin?.Caller, settled.Status, settled.Failure?.Code);
        return settled;
    }

    private static bool BadKey(string? key) => string.IsNullOrWhiteSpace(key) || key.Length > 200;

    private static string Actor(string? actor, string caller) => string.IsNullOrWhiteSpace(actor) ? caller : actor.Trim();

    private static Result<IReadOnlyList<Reference>> References(IReadOnlyList<ReferenceAsk>? asks)
    {
        var references = new List<Reference>();
        foreach (var ask in asks ?? [])
        {
            var reference = Reference.Of(ask.Kind, ask.Id);
            if (reference.IsFailure) return Result.Failure<IReadOnlyList<Reference>>(reference.Error);
            if (!references.Contains(reference.Value)) references.Add(reference.Value);
        }
        return references;
    }

    /// <summary>The whole request, so the same key with anything changed is another body.</summary>
    internal static string Hash<TAsk>(string kind, TAsk ask) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}:{JsonSerializer.Serialize(ask)}")));
}
