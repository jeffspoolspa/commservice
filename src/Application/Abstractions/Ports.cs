using Domain.Communications;
using Domain.Sources;
using Domain.Suppressions;

namespace Application.Abstractions;

/// <summary>The email provider, as the application asks it. Filled by Providers; nothing here names the provider.</summary>
public interface IEmailSender
{
    /// <param name="providerKey">The key the provider deduplicates on, so asking twice sends once.</param>
    Task<ProviderAnswer> Send(Communication email, string providerKey, CancellationToken ct);
}

/// <summary>The text carrier. It does not deduplicate: asking twice sends twice.</summary>
public interface ITextCarrier
{
    Task<ProviderAnswer> Send(Communication text, CancellationToken ct);
}

/// <summary>The carrier, asked to place a call: it rings the staff phone, then connects the customer. It does not
/// deduplicate: asking twice rings twice.</summary>
public interface ICallCarrier
{
    Task<ProviderAnswer> Place(Communication call, CancellationToken ct);

    /// <summary>Where a call we placed has got, by the id the carrier gave when it took the request. Null when the
    /// carrier could not say just now; ask again later.</summary>
    Task<CallProgressSeen?> Progress(string providerId, CancellationToken ct);
}

/// <summary>Where the carrier says a placed call has got. <see cref="Word"/> is its own word for an end that was
/// not a hang-up after talking (nobody answered, busy), else null. A null <see cref="Progress"/> means the carrier
/// no longer keeps this call's progress: that is not an end, only nothing more to ask.</summary>
public sealed record CallProgressSeen(CallProgress? Progress, string? Word = null)
{
    public static readonly CallProgressSeen NoLongerKept = new((CallProgress?)null);
}

/// <summary>The carrier's own record of the texts on our line, sent and received.</summary>
public interface ITextLog
{
    IAsyncEnumerable<TextSeen> Read(Window window, CancellationToken ct);
}

/// <summary>The carrier's log of finished calls.</summary>
public interface ICallLog
{
    IAsyncEnumerable<CallSeen> Read(Window window, CancellationToken ct);
}

/// <summary>A mailbox we read: what came in and what was sent from it. Read only.</summary>
public interface IMailbox
{
    /// <summary>The mailbox's own address, lower-cased; null when none is configured.</summary>
    string? Address { get; }

    /// <summary>The key its reading is kept under, and the provider its messages are held as.</summary>
    string Source => Domain.Sources.Source.Mailbox;
    string Provider => Outbound.Gmail;

    IAsyncEnumerable<MailSeen> Read(Window window, CancellationToken ct);
}

/// <summary>How far each provider history has been read, kept by the Ledger.</summary>
public interface ISources
{
    /// <summary>The source under this key; a new one, never read, when there is none yet.</summary>
    Task<Source> Get(string key, CancellationToken ct);

    Task Save(Source source, CancellationToken ct);
}

/// <summary>Who we must not send to, kept by the Ledger.</summary>
public interface ISuppressions
{
    /// <summary>The suppressions in force for a contact point.</summary>
    Task<IReadOnlyList<Suppression>> Active(string contactPoint, CancellationToken ct);

    /// <summary>False, and nothing recorded, when one of that scope is already in force for the contact point.</summary>
    Task<bool> Add(Suppression suppression, CancellationToken ct);

    /// <summary>Ends every suppression in force for the contact point; how many there were.</summary>
    Task<int> Lift(string contactPoint, DateTimeOffset at, CancellationToken ct);
}

/// <summary>What to look for. A contact point is a normalized phone number or email address.</summary>
public sealed record CommunicationQuery(
    string? ContactPoint, Reference? Reference, Channel? Channel, Direction? Direction, DateTimeOffset? Since,
    DateTimeOffset? Until, string? Cursor, int Limit, Guid? Thread = null);

/// <summary>Newest first. <see cref="Next"/> is the cursor for the page after this one; null on the last page.</summary>
public sealed record CommunicationPage(IReadOnlyList<Communication> Communications, string? Next);

/// <summary>The record of every communication, kept by the Ledger.</summary>
public interface ILedger
{
    /// <summary>Records a new communication and returns null; when its caller already used its key, records nothing
    /// and returns the communication held under it.</summary>
    Task<Communication?> Begin(Communication communication, CancellationToken ct);

    /// <summary>Replaces <paramref name="was"/> with <paramref name="now"/> only if the ledger still holds it as it
    /// was (same status, same attempt). False means another request moved it first.</summary>
    Task<bool> Swap(Communication was, Communication now, CancellationToken ct);

    /// <summary>Records a communication seen at a provider. False, and nothing recorded, when the ledger already
    /// holds that provider id.</summary>
    Task<bool> Add(Communication seen, CancellationToken ct);

    Task<Communication?> FindByProvider(string provider, string providerId, CancellationToken ct);

    /// <summary>Calls we placed to this number since <paramref name="since"/> that nothing has yet said the outcome
    /// of, oldest first.</summary>
    Task<IReadOnlyList<Communication>> PlacedCalls(string to, DateTimeOffset since, CancellationToken ct);

    /// <summary>The calls we placed since then that are not known to be over: still Sent, not yet Ended.</summary>
    Task<IReadOnlyList<Communication>> CallsUnderWay(DateTimeOffset since, CancellationToken ct);

    /// <summary>Emails callers asked us to send to this address between the two moments.</summary>
    Task<IReadOnlyList<Communication>> SentEmails(string to, DateTimeOffset from, DateTimeOffset until, CancellationToken ct);

    /// <summary>The threads of the emails held that meet this one (<see cref="MailThread.Meets"/>), its own among them
    /// once it is held.</summary>
    Task<IReadOnlyList<Guid>> ThreadsWith(MailThread mail, CancellationToken ct);

    /// <summary>Moves every email of the other threads into this one.</summary>
    Task Join(Guid thread, IReadOnlyList<Guid> others, CancellationToken ct);

    Task<Communication?> Find(Guid id, CancellationToken ct);

    Task<CommunicationPage> Search(CommunicationQuery query, CancellationToken ct);
}

/// <summary>The carrier's recording of a call. Null when it no longer has it.</summary>
public interface ICallRecordings
{
    Task<byte[]?> Fetch(string recordingId, CancellationToken ct);
}

/// <summary>What the transcriber made of a recording. <see cref="Text"/> is the transcript; otherwise
/// <see cref="Failure"/> says why not, and <see cref="Standing"/> is true when the reason is not this recording's
/// (no key, told to slow down, the transcriber is down): nothing more is tried this round.</summary>
public sealed record Heard(string? Text, string? Model, string? Failure, bool Standing, IReadOnlyList<Turn>? Turns = null)
{
    public static Heard Said(string text, string model, IReadOnlyList<Turn>? turns = null) => new(text, model, null, false, turns);
    public static Heard Refused(string failure) => new(null, null, failure, false);
    public static Heard Stopped(string failure) => new(null, null, failure, true);
}

public interface ITranscriber
{
    Task<Heard> Hear(byte[] recording, CancellationToken ct);
}

/// <summary>A call's transcript as held: its text, or why there is none yet and how often it was tried.</summary>
public sealed record TranscriptHeld(Guid Communication, string? Text, string? Model, DateTimeOffset? At, string? Failure, int Attempts,
    IReadOnlyList<Turn>? Turns = null);

public interface ITranscripts
{
    /// <summary>Recorded calls with no transcript that have not been given up on, newest first.</summary>
    Task<IReadOnlyList<(Guid Communication, string RecordingId)>> Waiting(int limit, int tries, CancellationToken ct);
    Task<TranscriptHeld?> Find(Guid communication, CancellationToken ct);
    Task Save(TranscriptHeld transcript, CancellationToken ct);
}

/// <summary>What the reader made of a transcript. <see cref="Digest"/> is the reading; otherwise
/// <see cref="Failure"/> says why not, and <see cref="Standing"/> is true when the reason is not this transcript's
/// (no key, told to slow down, the reader is down or misconfigured): nothing more is tried this round.</summary>
public sealed record Digested(Digest? Digest, string? Model, string? Failure, bool Standing)
{
    public static Digested Made(Digest digest, string model) => new(digest, model, null, false);
    public static Digested Refused(string failure) => new(null, null, failure, false);
    public static Digested Stopped(string failure) => new(null, null, failure, true);
}

public interface IDigester
{
    /// <summary>Reads one call's transcript. The direction says who rang whom; no number or name is passed.</summary>
    Task<Digested> Digest(Direction direction, string transcript, CancellationToken ct);
}

/// <summary>A call's digest as held: the reading, or why there is none yet and how often it was tried.
/// <see cref="Version"/> is the version of the reading asked for when it was made.</summary>
public sealed record DigestHeld(Guid Communication, Digest? Digest, string? Model, int Version, DateTimeOffset? At, string? Failure, int Attempts);

public interface IDigests
{
    /// <summary>Calls with a transcript and no digest of this version that have not been given up on, newest first.</summary>
    Task<IReadOnlyList<(Guid Communication, Direction Direction, string Transcript)>> Waiting(int limit, int tries, int version, CancellationToken ct);
    Task<DigestHeld?> Find(Guid communication, CancellationToken ct);
    Task Save(DigestHeld digest, CancellationToken ct);
}

/// <summary>A notice waiting to be delivered, with where it goes and what signs it.</summary>
public sealed record NoticeDue(Guid Id, string Type, Guid Communication, DateTimeOffset CreatedAt, int Attempts, Guid Subscription, string Url, string Secret);

public interface ISubscriptions
{
    Task Add(Domain.Notices.Subscription subscription, CancellationToken ct);
    /// <summary>The caller's subscriptions in force, oldest first.</summary>
    Task<IReadOnlyList<Domain.Notices.Subscription>> Of(string caller, CancellationToken ct);
    /// <summary>False when the caller has no such subscription in force.</summary>
    Task<bool> Remove(string caller, Guid id, DateTimeOffset at, CancellationToken ct);
}

/// <summary>The notices owed to subscribers. They are queued by the Ledger in the same write that changes the
/// communication, so none is lost and none is said of a change that did not happen.</summary>
public interface INotices
{
    /// <summary>Notices due now, of subscriptions in force, oldest first.</summary>
    Task<IReadOnlyList<NoticeDue>> Due(int limit, DateTimeOffset now, CancellationToken ct);
    Task Delivered(Guid id, DateTimeOffset at, CancellationToken ct);
    /// <summary>A null <paramref name="next"/> gives the notice up.</summary>
    Task Failed(Guid id, int attempts, DateTimeOffset? next, string failure, CancellationToken ct);
}

/// <summary>Posts a notice to a subscriber. Null when it was taken (any 2xx); otherwise why not, in a word or two.</summary>
public interface IWebhookWire
{
    Task<string?> Post(string url, IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct);
}

/// <summary>The body of a notice, as callers read communications. Null when its communication is gone.</summary>
public interface INoticeBodies
{
    Task<string?> Of(NoticeDue notice, CancellationToken ct);
}
