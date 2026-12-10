using Domain.Communications;
using Domain.Senders;
using Domain.Suppressions;

namespace Domain.Tests;

public class SuppressionTests
{
    private static readonly DateTimeOffset Noon = Make.Noon;
    private static readonly SenderBook Plain = new(new EmailSender("billing@example.com", "The Family", null, []), null, "+19125550100");

    private static Communication Sent(SenderBook? senders = null) =>
        Make.Email(senders: senders ?? Plain).Settled(new ProviderAnswer(ProviderOutcome.Accepted, "re-1"), Noon);

    private static EmailSeen Seen(EmailEvent what, bool permanent = false) => new("re-1", what, Noon.AddMinutes(1), permanent, "the provider's words");

    [Theory]
    [InlineData(Scope.All, Purpose.Transactional, true)]
    [InlineData(Scope.All, Purpose.Marketing, true)]
    [InlineData(Scope.Marketing, Purpose.Marketing, true)]
    [InlineData(Scope.Marketing, Purpose.Transactional, false)]
    public void A_marketing_suppression_stops_marketing_only(Scope scope, Purpose purpose, bool blocked) =>
        Assert.Equal(blocked, SuppressionRules.Blocks([new("pat@example.com", scope, Causes.Manual, Noon)], purpose));

    [Fact]
    public void With_no_suppression_nothing_is_blocked() => Assert.False(SuppressionRules.Blocks([], Purpose.Marketing));

    [Theory]
    [InlineData(EmailEvent.Bounced, true, Causes.Bounce)]
    [InlineData(EmailEvent.Complained, false, Causes.Complaint)]
    [InlineData(EmailEvent.Suppressed, false, Causes.ProviderList)]
    public void A_hard_bounce_a_complaint_and_the_providers_refusal_suppress_everything(EmailEvent what, bool permanent, string cause)
    {
        var email = Sent();
        Assert.Equal(new Suppression("pat@example.com", Scope.All, cause, Noon.AddMinutes(1), email.Id), SuppressionRules.Of(email, Seen(what, permanent)));
    }

    [Theory]
    [InlineData(EmailEvent.Bounced)]        // a soft bounce
    [InlineData(EmailEvent.Delivered)]
    [InlineData(EmailEvent.Delayed)]
    [InlineData(EmailEvent.Failed)]
    public void Anything_else_suppresses_nobody(EmailEvent what) => Assert.Null(SuppressionRules.Of(Sent(), Seen(what)));

    [Theory]
    [InlineData("STOP", ReplyKeyword.Stop)]
    [InlineData(" stop. ", ReplyKeyword.Stop)]
    [InlineData("Unsubscribe", ReplyKeyword.Stop)]
    [InlineData("START", ReplyKeyword.Start)]
    [InlineData("unstop", ReplyKeyword.Start)]
    [InlineData("Please stop by Tuesday", ReplyKeyword.None)]
    [InlineData("", ReplyKeyword.None)]
    [InlineData(null, ReplyKeyword.None)]
    public void Only_a_text_that_is_just_the_keyword_counts(string? body, ReplyKeyword keyword) =>
        Assert.Equal(keyword, SuppressionRules.Keyword(body));

    [Fact]
    public void A_stop_that_came_in_suppresses_its_sender_and_one_we_sent_suppresses_nobody()
    {
        var inbound = Observed.Text(Guid.NewGuid(), new TextSeen("1", Direction.Inbound, "9125550142", "+19125550100", "STOP", Noon, TextDelivery.Received));
        var ours = Observed.Text(Guid.NewGuid(), new TextSeen("2", Direction.Outbound, "+19125550100", "9125550142", "STOP", Noon, TextDelivery.Sent));

        Assert.Equal(new Suppression("+19125550142", Scope.All, Causes.StopReply, Noon, inbound.Id), SuppressionRules.OfReply(inbound));
        Assert.Null(SuppressionRules.OfReply(ours));
        Assert.False(SuppressionRules.Lifts(inbound));
        Assert.True(SuppressionRules.Lifts(inbound with { Content = new TextContent("Start") }));
    }

    [Fact]
    public void An_email_is_delivered_then_can_bounce_and_nothing_follows_a_bounce()
    {
        var delivered = Observed.Email(Sent(), Seen(EmailEvent.Delivered))!;
        Assert.Equal((Status.Delivered, Noon.AddMinutes(1)), (delivered.Status, delivered.DeliveredAt!.Value));
        Assert.Null(Observed.Email(delivered, Seen(EmailEvent.Delivered)));
        Assert.Null(Observed.Email(delivered, Seen(EmailEvent.Sent)));
        Assert.Null(Observed.Email(delivered, Seen(EmailEvent.Complained)));

        var bounced = Observed.Email(delivered, Seen(EmailEvent.Bounced, permanent: true))!;
        Assert.Equal((Status.Failed, Failure.NotDelivered, "the provider's words"), (bounced.Status, bounced.Failure!.Code, bounced.Failure.Detail));
        Assert.Null(Observed.Email(bounced, Seen(EmailEvent.Delivered)));
    }

    [Theory]
    [InlineData(EmailEvent.Bounced, false)]     // soft: the provider tries again
    [InlineData(EmailEvent.Delayed, false)]
    [InlineData(EmailEvent.Sent, false)]
    public void A_soft_bounce_or_a_delay_leaves_a_sent_email_sent(EmailEvent what, bool permanent) =>
        Assert.Null(Observed.Email(Sent(), Seen(what, permanent)));

    [Theory]
    [InlineData(EmailEvent.Failed)]
    [InlineData(EmailEvent.Suppressed)]
    public void An_email_the_provider_could_not_send_has_failed(EmailEvent what) =>
        Assert.Equal(Status.Failed, Observed.Email(Sent(), Seen(what))!.Status);

    [Fact]
    public void An_email_with_a_blind_copy_takes_only_a_delivery_from_a_report()
    {
        var copied = Sent(Make.Senders);    // the team's blind copy is on it

        Assert.False(Observed.SoleRecipient(copied));
        Assert.Equal(Status.Delivered, Observed.Email(copied, Seen(EmailEvent.Delivered))!.Status);
        Assert.Null(Observed.Email(copied, Seen(EmailEvent.Bounced, permanent: true)));
    }

    [Fact]
    public void A_suppressed_send_has_failed_before_it_went()
    {
        var refused = Make.Text().Suppressed();
        Assert.Equal((Status.Failed, Failure.Suppressed, (string?)null), (refused.Status, refused.Failure!.Code, refused.ProviderId));
        Assert.Equal(Replay.Answer, Sends.Of(refused, refused.Origin!.BodyHash, Noon.AddHours(1)));
    }
}
