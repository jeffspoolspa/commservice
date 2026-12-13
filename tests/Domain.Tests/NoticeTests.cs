using Domain.Communications;
using Domain.Notices;

namespace Domain.Tests;

public class NoticeTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static Communication Text(Direction direction, Status status, DateTimeOffset at) =>
        Observed.Text(Guid.NewGuid(), new TextSeen("p-1", direction, "+19125550142", "+19125550100", "Hi", at,
            direction == Direction.Inbound ? TextDelivery.Received : TextDelivery.Sent)) with { Status = status };

    [Fact]
    public void What_comes_in_is_received_and_what_of_ours_is_found_is_recorded()
    {
        Assert.Equal(Notice.Received, Notice.Of(null, Text(Direction.Inbound, Status.Received, Noon), Noon));
        Assert.Equal(Notice.Recorded, Notice.Of(null, Text(Direction.Outbound, Status.Sent, Noon), Noon));
    }

    [Fact]
    public void A_status_that_moves_is_an_update_but_not_the_answer_to_the_one_who_asked()
    {
        var sent = Text(Direction.Outbound, Status.Sent, Noon);
        Assert.Equal(Notice.Updated, Notice.Of(sent, sent with { Status = Status.Delivered }, Noon));
        Assert.Null(Notice.Of(sent, sent, Noon));
        Assert.Null(Notice.Of(sent with { Status = Status.Requested }, sent, Noon));
        Assert.Null(Notice.Of(null, sent with { Status = Status.Requested }, Noon));
    }

    [Fact]
    public void Nothing_is_said_of_what_happened_more_than_a_day_ago()
    {
        Assert.Null(Notice.Of(null, Text(Direction.Inbound, Status.Received, Noon.AddHours(-25)), Noon));
        Assert.Null(Notice.OfCall(Notice.Digested, Noon.AddHours(-25), Noon));
        Assert.Equal(Notice.Digested, Notice.OfCall(Notice.Digested, Noon.AddHours(-1), Noon));
    }

    [Fact]
    public void A_failed_delivery_waits_longer_each_time_and_is_given_up_after_the_seventh_wait()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), Notice.Wait(1));
        Assert.True(Enumerable.Range(1, 6).All(n => Notice.Wait(n) < Notice.Wait(n + 1)));
        Assert.Null(Notice.Wait(8));
    }

    [Theory]
    [InlineData("https://leads.example.com/hooks/comms", null)]
    [InlineData("http://leads.example.com/hooks", "url must be an absolute https address")]
    [InlineData("https://user:pw@leads.example.com/", "url must be an absolute https address")]
    [InlineData("https://10.0.0.5/hook", "url must name a public host")]
    [InlineData("https://localhost/hook", "url must name a public host")]
    [InlineData("https://db.internal/hook", "url must name a public host")]
    [InlineData("not a url", "url must be an absolute https address")]
    public void A_webhook_is_a_public_https_address(string url, string? problem) =>
        Assert.Equal(problem, Subscription.Problem(url, null));

    [Fact]
    public void A_webhook_names_only_events_there_are_and_none_means_all()
    {
        Assert.Null(Subscription.Problem("https://a.example.com/", [Notice.Received, Notice.Digested]));
        Assert.StartsWith("unknown event 'text.received'", Subscription.Problem("https://a.example.com/", ["text.received"]));
        Assert.Null(Subscription.Problem("http://localhost:5000/x", null, insecure: true));
        var all = new Subscription(Guid.NewGuid(), "leads", "https://a.example.com/", [], "whsec_x", Noon);
        Assert.True(all.Wants(Notice.Updated));
        Assert.False((all with { Events = [Notice.Received] }).Wants(Notice.Updated));
    }

    [Fact]
    public void A_placed_call_getting_further_is_told_of_though_its_status_stands()
    {
        var placed = Outbound.Call(Guid.NewGuid(), new Origin("billing-app", "c1", "h", "pat", null), Purpose.Transactional,
            new Domain.Senders.SenderBook(null, null, "+19125550100", "+19125550111"), "9125550142", null, [], Noon)
            .Settled(new ProviderAnswer(ProviderOutcome.Accepted, "ringout:1"), Noon);
        var ringing = placed.Progressed(CallProgress.RingingFirst, null)!;

        Assert.Equal(Notice.Updated, Notice.Of(placed, ringing, Noon));
        Assert.Equal(Notice.Updated, Notice.Of(ringing, ringing.Progressed(CallProgress.Connected, null)!, Noon));
        Assert.Null(Notice.Of(ringing, ringing, Noon));
    }
}
