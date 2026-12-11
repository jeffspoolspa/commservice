using Application.Abstractions;
using Application.Notifying;
using Domain.Notices;

namespace Application.Tests;

public class NotifyingTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class Owed : INotices, INoticeBodies, IWebhookWire, ISubscriptions
    {
        public List<NoticeDue> Waiting { get; } = [];
        public List<Guid> Done { get; } = [];
        public List<(Guid Id, int Attempts, DateTimeOffset? Next, string Failure)> Missed { get; } = [];
        public List<(string Url, IReadOnlyDictionary<string, string> Headers, string Body)> Posted { get; } = [];
        public Func<string, string?> Answer { get; set; } = _ => null;
        public List<Subscription> Held { get; } = [];

        public Task<IReadOnlyList<NoticeDue>> Due(int limit, DateTimeOffset now, CancellationToken ct) => Task.FromResult<IReadOnlyList<NoticeDue>>([.. Waiting.Take(limit)]);
        public Task Delivered(Guid id, DateTimeOffset at, CancellationToken ct) { lock (Done) Done.Add(id); return Task.CompletedTask; }
        public Task Failed(Guid id, int attempts, DateTimeOffset? next, string failure, CancellationToken ct) { lock (Missed) Missed.Add((id, attempts, next, failure)); return Task.CompletedTask; }
        public Task<string?> Of(NoticeDue notice, CancellationToken ct) => Task.FromResult<string?>(notice.Type == "gone" ? null : $"{{\"type\":\"{notice.Type}\"}}");
        public Task<string?> Post(string url, IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct) { lock (Posted) Posted.Add((url, headers, body)); return Task.FromResult(Answer(url)); }
        public Task Add(Subscription subscription, CancellationToken ct) { Held.Add(subscription); return Task.CompletedTask; }
        public Task<IReadOnlyList<Subscription>> Of(string caller, CancellationToken ct) => Task.FromResult<IReadOnlyList<Subscription>>([.. Held.Where(s => s.Caller == caller)]);
        public Task<bool> Remove(string caller, Guid id, DateTimeOffset at, CancellationToken ct) => Task.FromResult(Held.RemoveAll(s => s.Caller == caller && s.Id == id) == 1);
    }

    private static NoticeDue Due(Guid subscription, string url, int attempts = 0, string type = Notice.Received) =>
        new(Guid.NewGuid(), type, Guid.NewGuid(), Noon, attempts, subscription, url, "whsec_" + Convert.ToBase64String(new byte[24]));

    [Fact]
    public void A_notice_is_signed_the_standard_way()
    {
        // The worked example of the Standard Webhooks specification.
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var headers = WebhookSignature.Headers("whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", id, DateTimeOffset.FromUnixTimeSeconds(1614265330), "{\"test\": 2432232314}");
        var expected = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(Convert.FromBase64String("MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"),
            System.Text.Encoding.UTF8.GetBytes($"{id}.1614265330.{{\"test\": 2432232314}}")));
        Assert.Equal((id.ToString(), "1614265330", $"v1,{expected}"), (headers["webhook-id"], headers["webhook-timestamp"], headers["webhook-signature"]));
    }

    [Fact]
    public async Task What_is_due_is_posted_signed_and_marked_delivered()
    {
        var owed = new Owed();
        owed.Waiting.Add(Due(Guid.NewGuid(), "https://a.example.com/h"));

        Assert.Equal(new DeliveryRound(1, 0), await new Delivering(owed, owed, owed, new Clock(Noon)).Run(10, default));

        var (url, headers, body) = owed.Posted.Single();
        Assert.Equal(("https://a.example.com/h", "{\"type\":\"communication.received\"}"), (url, body));
        Assert.Equal(owed.Waiting[0].Id.ToString(), headers["webhook-id"]);
        Assert.StartsWith("v1,", headers["webhook-signature"]);
        Assert.Equal([owed.Waiting[0].Id], owed.Done);
    }

    [Fact]
    public async Task One_not_taken_is_tried_later_and_holds_back_only_its_own_subscribers_next()
    {
        var owed = new Owed { Answer = url => url.Contains("down") ? "answered 500" : null };
        var (down, up) = (Guid.NewGuid(), Guid.NewGuid());
        owed.Waiting.AddRange([Due(down, "https://down.example.com/"), Due(down, "https://down.example.com/"), Due(up, "https://up.example.com/")]);

        Assert.Equal(new DeliveryRound(1, 1), await new Delivering(owed, owed, owed, new Clock(Noon)).Run(10, default));

        Assert.Equal((owed.Waiting[0].Id, 1, (DateTimeOffset?)Noon.AddSeconds(5), "answered 500"), owed.Missed.Single());
        Assert.Equal([owed.Waiting[2].Id], owed.Done);
        Assert.Equal(2, owed.Posted.Count);
    }

    [Fact]
    public async Task After_the_last_wait_a_notice_is_given_up_and_one_whose_communication_is_gone_at_once()
    {
        var owed = new Owed { Answer = _ => "answered 410" };
        owed.Waiting.AddRange([Due(Guid.NewGuid(), "https://a.example.com/", attempts: 7), Due(Guid.NewGuid(), "https://b.example.com/", type: "gone")]);

        await new Delivering(owed, owed, owed, new Clock(Noon)).Run(10, default);

        Assert.Contains((owed.Waiting[0].Id, 8, (DateTimeOffset?)null, "answered 410"), owed.Missed);
        Assert.Contains((owed.Waiting[1].Id, 1, (DateTimeOffset?)null, "communication_gone"), owed.Missed);
    }

    [Fact]
    public async Task A_caller_makes_lists_and_removes_its_own_webhooks_and_sees_the_secret_once()
    {
        var owed = new Owed();
        var subscribing = new Subscribing(owed, new Clock(Noon));

        var made = await subscribing.Add("leads", "https://leads.example.com/h", [Notice.Received, Notice.Received], false, default);
        Assert.StartsWith("whsec_", made.Value.Secret);
        Assert.Equal([Notice.Received], made.Value.Events);
        Assert.True((await subscribing.Add("leads", "http://leads.example.com/h", null, false, default)).IsFailure);

        Assert.Empty(await subscribing.Of("other", default));
        Assert.True((await subscribing.Remove("other", made.Value.Id, default)).IsFailure);
        Assert.True((await subscribing.Remove("leads", made.Value.Id, default)).IsSuccess);
        Assert.Empty(await subscribing.Of("leads", default));
    }
}
