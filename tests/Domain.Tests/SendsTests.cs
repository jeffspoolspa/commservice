using Domain.Communications;

namespace Domain.Tests;

/// <summary>One key, one communication: what a repeated request does.</summary>
public class SendsTests
{
    private static readonly ProviderAnswer Accepted = new(ProviderOutcome.Accepted, "p-1");
    private static readonly ProviderAnswer Refused = new(ProviderOutcome.Refused);
    private static readonly ProviderAnswer NotTaken = new(ProviderOutcome.NotTaken);
    private static readonly ProviderAnswer Unanswered = new(ProviderOutcome.Unanswered);

    [Fact]
    public void The_same_key_with_another_body_is_a_mismatch_whatever_the_state() =>
        Assert.Equal(Replay.Mismatch, Sends.Of(Make.Text().Settled(Accepted, Make.Noon), "other", Make.Noon));

    [Fact]
    public void A_communication_that_went_answers_as_it_stands()
    {
        Assert.Equal(Replay.Answer, Sends.Of(Make.Text().Settled(Accepted, Make.Noon), "h", Make.Noon.AddDays(30)));
        Assert.Equal(Replay.Answer, Sends.Of(Make.Email().Settled(Accepted, Make.Noon), "h", Make.Noon.AddDays(30)));
    }

    [Fact]
    public void A_refusal_answers_as_it_stands()
    {
        Assert.Equal(Replay.Answer, Sends.Of(Make.Text().Settled(Refused, Make.Noon), "h", Make.Noon));
        Assert.Equal(Replay.Answer, Sends.Of(Make.Text(to: "nope"), "h", Make.Noon));
    }

    [Fact]
    public void What_the_provider_did_not_take_sent_nothing_so_it_is_asked_again()
    {
        Assert.Equal(Replay.RunAgain, Sends.Of(Make.Text().Settled(NotTaken, Make.Noon), "h", Make.Noon.AddDays(2)));
        Assert.Equal(Replay.RunAgain, Sends.Of(Make.Email().Settled(NotTaken, Make.Noon), "h", Make.Noon.AddDays(2)));
    }

    [Fact]
    public void A_text_that_may_have_gone_is_never_sent_twice() =>
        Assert.Equal(Replay.Answer, Sends.Of(Make.Text().Settled(Unanswered, Make.Noon), "h", Make.Noon.AddMinutes(1)));

    [Fact]
    public void An_email_that_may_have_gone_is_asked_again_while_the_provider_remembers_the_key()
    {
        var unconfirmed = Make.Email().Settled(Unanswered, Make.Noon);
        Assert.Equal(Replay.RunAgain, Sends.Of(unconfirmed, "h", Make.Noon.AddHours(22)));
        Assert.Equal(Replay.Answer, Sends.Of(unconfirmed, "h", Make.Noon.AddHours(23)));
    }

    [Fact]
    public void A_request_still_in_flight_is_in_progress() =>
        Assert.Equal(Replay.InProgress, Sends.Of(Make.Text(), "h", Make.Noon.AddMinutes(5)));

    [Fact]
    public void A_text_in_flight_too_long_is_abandoned_not_sent_again() =>
        Assert.Equal(Replay.Abandon, Sends.Of(Make.Text(), "h", Make.Noon.AddMinutes(5).AddSeconds(1)));

    [Fact]
    public void An_email_in_flight_too_long_is_asked_again() =>
        Assert.Equal(Replay.RunAgain, Sends.Of(Make.Email(), "h", Make.Noon.AddMinutes(6)));

    [Fact]
    public void A_restart_counts_as_in_flight_from_the_restart()
    {
        var restarted = Make.Email().Settled(NotTaken, Make.Noon).Restarted(Make.Noon.AddHours(1));
        Assert.Equal(Status.Requested, restarted.Status);
        Assert.Equal(Replay.InProgress, Sends.Of(restarted, "h", Make.Noon.AddHours(1).AddMinutes(1)));
    }

    [Fact]
    public void The_provider_key_is_per_caller_and_key()
    {
        Assert.Equal(Sends.ProviderKey("a", "k"), Sends.ProviderKey("a", "k"));
        Assert.NotEqual(Sends.ProviderKey("a", "k"), Sends.ProviderKey("b", "k"));
        Assert.Equal(32, Sends.ProviderKey("a", "k").Length);
    }
}
