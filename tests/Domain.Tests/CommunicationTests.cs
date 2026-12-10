using Domain.Communications;

namespace Domain.Tests;

public class CommunicationTests
{
    [Fact]
    public void A_text_starts_requested_from_the_line_to_the_normalized_number()
    {
        var text = Make.Text();
        Assert.Equal((Status.Requested, "+19125550100", "+19125550142", Channel.Text, Direction.Outbound),
            (text.Status, text.From, text.To, text.Channel, text.Direction));
    }

    [Fact]
    public void A_text_to_what_is_not_a_number_is_a_failed_communication_kept_as_it_was_given()
    {
        var text = Make.Text(to: " not a number ");
        Assert.Equal((Status.Failed, Failure.InvalidPhone, "not a number"), (text.Status, text.Failure!.Code, text.To));
    }

    [Fact]
    public void With_no_line_configured_a_text_is_refused_rather_than_sent_from_a_guess()
    {
        var text = Make.Text(senders: Make.Senders with { TextLine = null });
        Assert.Equal((Status.Failed, Failure.SenderNotConfigured, ""), (text.Status, text.Failure!.Code, text.From));
    }

    [Fact]
    public void The_purpose_picks_the_email_sender()
    {
        Assert.Equal("billing@example.com", Make.Email().From);
        Assert.Equal("news@news.example.com", Make.Email(purpose: Purpose.Marketing).From);
    }

    [Fact]
    public void With_no_marketing_sender_a_marketing_email_is_refused()
    {
        var email = Make.Email(purpose: Purpose.Marketing, senders: Make.Senders with { Marketing = null });
        Assert.Equal((Status.Failed, Failure.SenderNotConfigured), (email.Status, email.Failure!.Code));
    }

    [Fact]
    public void The_team_is_copied_blind_unless_it_is_already_on_the_message()
    {
        Assert.Equal(["billing@example.com"], ((EmailContent)Make.Email().Content).Bcc);
        Assert.Empty(((EmailContent)Make.Email(to: "Billing@Example.com").Content).Bcc);
        Assert.Empty(((EmailContent)Make.Email(cc: "billing@example.com").Content).Bcc);
    }

    [Fact]
    public void An_email_to_what_is_not_an_address_is_a_failed_communication()
    {
        var email = Make.Email(to: "pat at example");
        Assert.Equal((Status.Failed, Failure.InvalidEmail), (email.Status, email.Failure!.Code));
    }

    [Theory]
    [InlineData(ProviderOutcome.Accepted, Status.Sent, null)]
    [InlineData(ProviderOutcome.Refused, Status.Failed, Failure.ProviderRefused)]
    [InlineData(ProviderOutcome.NotTaken, Status.Failed, Failure.ProviderNotTaken)]
    [InlineData(ProviderOutcome.Unanswered, Status.Unconfirmed, Failure.ProviderUnanswered)]
    public void The_providers_answer_settles_it(ProviderOutcome outcome, Status status, string? failure)
    {
        var settled = Make.Text().Settled(new ProviderAnswer(outcome, outcome == ProviderOutcome.Accepted ? "rc-1" : null, "detail"), Make.Noon.AddSeconds(1));
        Assert.Equal((status, failure), (settled.Status, settled.Failure?.Code));
        Assert.Equal(outcome == ProviderOutcome.Accepted ? Make.Noon.AddSeconds(1) : null, settled.SentAt);
    }

    [Fact]
    public void Only_a_requested_communication_can_be_settled()
    {
        var sent = Make.Text().Settled(new ProviderAnswer(ProviderOutcome.Accepted, "rc-1"), Make.Noon);
        Assert.Throws<InvalidOperationException>(() => sent.Settled(new ProviderAnswer(ProviderOutcome.Refused), Make.Noon));
    }

    [Theory]
    [InlineData(200, "id-1", ProviderOutcome.Accepted)]
    [InlineData(200, null, ProviderOutcome.Unanswered)]   // a yes that names no message
    [InlineData(400, null, ProviderOutcome.Refused)]
    [InlineData(422, null, ProviderOutcome.Refused)]
    [InlineData(401, null, ProviderOutcome.NotTaken)]
    [InlineData(403, null, ProviderOutcome.NotTaken)]
    [InlineData(408, null, ProviderOutcome.NotTaken)]
    [InlineData(429, null, ProviderOutcome.NotTaken)]
    [InlineData(500, null, ProviderOutcome.Unanswered)]
    [InlineData(503, null, ProviderOutcome.Unanswered)]
    [InlineData(null, null, ProviderOutcome.Unanswered)]
    public void What_a_providers_http_answer_means(int? status, string? id, ProviderOutcome outcome) =>
        Assert.Equal(outcome, ProviderAnswer.Of(status, id, "body").Outcome);

    [Theory]
    [InlineData("invoice", "123", true)]
    [InlineData("work_order", "WO:77:a", true)]
    [InlineData("Invoice", "123", false)]
    [InlineData("", "123", false)]
    [InlineData("invoice", "", false)]
    [InlineData("in voice", "1", false)]
    public void A_reference_is_a_plain_kind_and_an_id(string kind, string id, bool ok) =>
        Assert.Equal(ok, Reference.Of(kind, id).IsSuccess);
}
