using Application.Abstractions;
using Domain.Communications;
using Domain.Senders;
using Microsoft.Extensions.Options;

namespace Application.Tests;

internal sealed class Clock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>The ledger's contract, in memory: one communication per (caller, key), and a swap that only moves a
/// record still as the mover last saw it.</summary>
internal sealed class MemoryLedger : ILedger
{
    public List<Communication> Held { get; } = [];

    public Task<Communication?> Begin(Communication communication, CancellationToken ct)
    {
        var held = Held.SingleOrDefault(c => c.Origin is { } o && (o.Caller, o.Key) == (communication.Origin!.Caller, communication.Origin.Key));
        if (held is null) Held.Add(communication);
        return Task.FromResult(held);
    }

    public Task<bool> Swap(Communication was, Communication now, CancellationToken ct)
    {
        var at = Held.FindIndex(c => c.Id == was.Id && c.Status == was.Status && c.AttemptedAt == was.AttemptedAt);
        if (at < 0) return Task.FromResult(false);
        Held[at] = now;
        return Task.FromResult(true);
    }

    public Task<bool> Add(Communication seen, CancellationToken ct)
    {
        if (Held.Any(c => c.Provider == seen.Provider && c.ProviderId == seen.ProviderId)) return Task.FromResult(false);
        Held.Add(seen);
        return Task.FromResult(true);
    }

    public Task<Communication?> FindByProvider(string provider, string providerId, CancellationToken ct) =>
        Task.FromResult(Held.SingleOrDefault(c => c.Provider == provider && c.ProviderId == providerId));

    public Task<IReadOnlyList<Communication>> PlacedCalls(string to, DateTimeOffset since, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Communication>>([.. Held.Where(c => c is { Channel: Channel.Call, Direction: Direction.Outbound,
            Status: Status.Sent, Origin: not null } && c.To == to && c.OccurredAt >= since).OrderBy(c => c.OccurredAt)]);

    public Task<IReadOnlyList<Communication>> CallsUnderWay(DateTimeOffset since, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Communication>>([.. Held.Where(c => c is { Channel: Channel.Call, Direction: Direction.Outbound,
            Status: Status.Sent, Origin: not null, ProviderId: not null } && c.OccurredAt >= since
            && (c.Content as CallContent)?.Progress != CallProgress.Ended).OrderBy(c => c.OccurredAt)]);

    public Task<IReadOnlyList<Communication>> SentEmails(string to, DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Communication>>([.. Held.Where(c => c is { Channel: Channel.Email, Direction: Direction.Outbound,
            Origin: not null } && c.To == to && c.OccurredAt >= from && c.OccurredAt <= until)]);

    public Task<IReadOnlyList<Guid>> ThreadsWith(MailThread mail, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Guid>>([.. Held.Where(c => c.Content is EmailContent { Thread: { } thread } && thread.Meets(mail)).Select(c => c.ThreadId!.Value).Distinct()]);

    public Task Join(Guid thread, IReadOnlyList<Guid> others, CancellationToken ct)
    {
        for (var at = 0; at < Held.Count; at++)
            if (Held[at].ThreadId is { } was && others.Contains(was)) Held[at] = Held[at] with { ThreadId = thread };
        return Task.CompletedTask;
    }

    public Task<Communication?> Find(Guid id, CancellationToken ct) => Task.FromResult(Held.SingleOrDefault(c => c.Id == id));

    public CommunicationQuery? Asked { get; private set; }

    public Task<CommunicationPage> Search(CommunicationQuery query, CancellationToken ct)
    {
        Asked = query;
        return Task.FromResult(new CommunicationPage([], null));
    }
}

/// <summary>Both providers. Answers what it is told to, or throws; counts what it was asked.</summary>
internal sealed class Provider : IEmailSender, ITextCarrier, ICallCarrier
{
    public Func<Communication, ProviderAnswer> Answer { get; set; } = _ => new(ProviderOutcome.Accepted, "p-1");
    public List<Communication> Asked { get; } = [];
    public List<string> Keys { get; } = [];

    public Task<ProviderAnswer> Send(Communication email, string providerKey, CancellationToken ct)
    {
        Keys.Add(providerKey);
        return Send(email, ct);
    }

    public Task<ProviderAnswer> Place(Communication call, CancellationToken ct) => Send(call, ct);

    /// <summary>Where each placed call has got, by the carrier's id; one not named cannot be told of just now.</summary>
    public Dictionary<string, CallProgressSeen> Progresses { get; } = [];
    public List<string> AskedProgress { get; } = [];

    public Task<CallProgressSeen?> Progress(string providerId, CancellationToken ct)
    {
        AskedProgress.Add(providerId);
        return Task.FromResult(Progresses.GetValueOrDefault(providerId));
    }

    public Task<ProviderAnswer> Send(Communication text, CancellationToken ct)
    {
        Asked.Add(text);
        return Task.FromResult(Answer(text));
    }
}

/// <summary>Suppressions in memory: one in force per contact point and scope.</summary>
internal sealed class MemorySuppressions : ISuppressions
{
    public List<Domain.Suppressions.Suppression> Held { get; } = [];

    public Task<IReadOnlyList<Domain.Suppressions.Suppression>> Active(string contactPoint, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Domain.Suppressions.Suppression>>([.. Held.Where(s => s.ContactPoint == contactPoint)]);

    public Task<bool> Add(Domain.Suppressions.Suppression suppression, CancellationToken ct)
    {
        if (Held.Any(s => (s.ContactPoint, s.Scope) == (suppression.ContactPoint, suppression.Scope))) return Task.FromResult(false);
        Held.Add(suppression);
        return Task.FromResult(true);
    }

    public Task<int> Lift(string contactPoint, DateTimeOffset at, CancellationToken ct) =>
        Task.FromResult(Held.RemoveAll(s => s.ContactPoint == contactPoint));
}

/// <summary>Where each history has been read to, in memory.</summary>
internal sealed class MemorySources : ISources
{
    public Dictionary<string, Domain.Sources.Source> Held { get; } = [];
    public Task<Domain.Sources.Source> Get(string key, CancellationToken ct) =>
        Task.FromResult(Held.GetValueOrDefault(key) ?? Domain.Sources.Source.New(key));
    public Task Save(Domain.Sources.Source source, CancellationToken ct) { Held[source.Key] = source; return Task.CompletedTask; }
}

/// <summary>A provider's history: answers each window from a script, and keeps the windows it was asked for.</summary>
internal sealed class History : ITextLog, ICallLog, IMailbox
{
    public List<Domain.Sources.Window> Asked { get; } = [];
    public Func<Domain.Sources.Window, IEnumerable<TextSeen>> Texts { get; set; } = _ => [];
    public Func<Domain.Sources.Window, IEnumerable<CallSeen>> Calls { get; set; } = _ => [];
    public Func<Domain.Sources.Window, IEnumerable<MailSeen>> Mail { get; set; } = _ => [];
    public string? Address => "inbox@example.com";

    async IAsyncEnumerable<MailSeen> IMailbox.Read(Domain.Sources.Window window, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        Asked.Add(window);
        await Task.Yield();
        foreach (var seen in Mail(window)) yield return seen;
    }

    public async IAsyncEnumerable<TextSeen> Read(Domain.Sources.Window window, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        Asked.Add(window);
        await Task.Yield();
        foreach (var seen in Texts(window)) yield return seen;
    }

    async IAsyncEnumerable<CallSeen> ICallLog.Read(Domain.Sources.Window window, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        Asked.Add(window);
        await Task.Yield();
        foreach (var seen in Calls(window)) yield return seen;
    }
}

internal static class Book
{
    internal static readonly SenderBook Senders = new(
        new EmailSender("billing@example.com", "The Family", "billing@example.com", ["billing@example.com"]),
        null,
        "+19125550100", "+19125550111");

    /// <summary>Senders with no blind copy, so an email has its one recipient.</summary>
    internal static readonly SenderBook Plain = new(
        new EmailSender("billing@example.com", "The Family", null, []),
        new EmailSender("news@news.example.com", "The Family", "billing@example.com", []),
        "+19125550100");
}

internal sealed class Monitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;
    public T Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

/// <summary>An HTTP stack that answers from a script and keeps what it was sent.</summary>
internal sealed class Wire(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
{
    public List<(HttpRequestMessage Request, string Body)> Sent { get; } = [];

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Sent.Add((request, body));
        return answer(request, body);
    }

    internal static HttpResponseMessage Json(int status, string body) =>
        new((System.Net.HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
}
