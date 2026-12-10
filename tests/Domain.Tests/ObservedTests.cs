using Domain.Communications;
using Domain.Senders;
using Domain.Sources;

namespace Domain.Tests;

/// <summary>What is seen at the carrier, as a communication; and how far a history has been read.</summary>
public class ObservedTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly SenderBook Senders = new(null, null, "+19125550100");

    private static TextSeen Seen(TextDelivery delivery, Direction direction = Direction.Outbound, string id = "501") =>
        new(id, direction, "(912) 555-0100", "9125550142", "On our way.", Noon, delivery, Noon.AddMinutes(1));

    [Fact]
    public void A_text_that_came_in_is_received_and_nobody_asked_for_it()
    {
        var text = Observed.Text(Guid.NewGuid(), new TextSeen("77", Direction.Inbound, "912-555-0142", "+19125550100", "Thanks!", Noon, TextDelivery.Received));

        Assert.Equal((Channel.Text, Direction.Inbound, Status.Received, "+19125550142", "+19125550100"),
            (text.Channel, text.Direction, text.Status, text.From, text.To));
        Assert.Null(text.Origin);
        Assert.Null(text.Purpose);
        Assert.Equal(("ringcentral", "77", Noon), (text.Provider, text.ProviderId, text.OccurredAt));
        Assert.Equal("Thanks!", ((TextContent)text.Content).Body);
        Assert.Null(text.SentAt);
    }

    [Theory]
    [InlineData(TextDelivery.Queued, Status.Sent)]
    [InlineData(TextDelivery.Sent, Status.Sent)]
    [InlineData(TextDelivery.Delivered, Status.Delivered)]
    [InlineData(TextDelivery.Failed, Status.Failed)]
    public void A_text_typed_in_the_carriers_app_stands_where_the_carrier_says(TextDelivery delivery, Status status)
    {
        var text = Observed.Text(Guid.NewGuid(), Seen(delivery));

        Assert.Equal((Direction.Outbound, status), (text.Direction, text.Status));
        Assert.Equal(delivery == TextDelivery.Failed ? Failure.NotDelivered : null, text.Failure?.Code);
        Assert.Equal(delivery == TextDelivery.Delivered ? Noon.AddMinutes(1) : null, text.DeliveredAt);
        Assert.Equal(delivery == TextDelivery.Failed ? null : Noon, text.SentAt);
    }

    [Fact]
    public void A_text_we_sent_moves_forward_and_keeps_who_asked()
    {
        var origin = new Origin("billing-app", "k1", "h", "pat", "reminder");
        var ours = Outbound.Text(Guid.NewGuid(), origin, Purpose.Transactional, Senders, "9125550142", "On our way.", [], Noon)
            .Settled(new ProviderAnswer(ProviderOutcome.Accepted, "501"), Noon);

        var delivered = Observed.Text(ours, Seen(TextDelivery.Delivered))!;

        Assert.Equal((Status.Delivered, Noon.AddMinutes(1), origin, Purpose.Transactional),
            (delivered.Status, delivered.DeliveredAt!.Value, delivered.Origin, delivered.Purpose!.Value));
        // Seen again the same, or seen behind where we hold it: nothing to change.
        Assert.Null(Observed.Text(delivered, Seen(TextDelivery.Delivered)));
        Assert.Null(Observed.Text(delivered, Seen(TextDelivery.Sent)));
        Assert.Null(Observed.Text(ours, Seen(TextDelivery.Queued)));
        Assert.Equal((Status.Failed, Failure.NotDelivered),
            (Observed.Text(ours, Seen(TextDelivery.Failed))!.Status, Observed.Text(ours, Seen(TextDelivery.Failed))!.Failure!.Code));
    }

    [Fact]
    public void A_text_of_ours_is_left_alone_until_our_own_record_has_settled()
    {
        Assert.True(Observed.StillSettling(Seen(TextDelivery.Sent), Noon.AddSeconds(30)));
        Assert.False(Observed.StillSettling(Seen(TextDelivery.Sent), Noon + Observed.Settling));
        Assert.False(Observed.StillSettling(Seen(TextDelivery.Received, Direction.Inbound), Noon.AddSeconds(1)));
    }

    [Theory]
    [InlineData("Accepted", Status.Answered)]
    [InlineData("Call connected", Status.Answered)]
    [InlineData("Voicemail", Status.Voicemail)]
    [InlineData("Missed", Status.Missed)]
    [InlineData("Hang Up", Status.Missed)]
    [InlineData("Something New", Status.Missed)]
    [InlineData(null, Status.Missed)]
    public void A_call_is_answered_voicemail_or_missed_by_the_carriers_word(string? result, Status status)
    {
        var call = Observed.Call(Guid.NewGuid(), new CallSeen("c-1", Direction.Inbound, "+19125550142", "ext:101", Noon, 95, result));

        Assert.Equal((Channel.Call, Direction.Inbound, status, "+19125550142", "ext:101"),
            (call.Channel, call.Direction, call.Status, call.From, call.To));
        Assert.Equal(new CallContent(95, result, null), call.Content);
        Assert.Null(call.Origin);
    }

    [Fact]
    public void A_call_seen_again_changes_only_when_the_log_does()
    {
        var seen = new CallSeen("c-1", Direction.Outbound, "+19125550100", "+19125550142", Noon, 60, "Call connected");
        var held = Observed.Call(Guid.NewGuid(), seen);

        Assert.Null(Observed.Call(held, seen));
        var recorded = Observed.Call(held, seen with { RecordingId = "rec-9" })!;
        Assert.Equal((held.Id, "rec-9"), (recorded.Id, ((CallContent)recorded.Content).RecordingId));
    }

    [Fact]
    public void The_first_read_starts_three_months_back_a_week_at_a_time()
    {
        var first = Source.New(Source.Texts).Next(Noon);

        Assert.Equal((Noon.AddDays(-90), Noon.AddDays(-83)), (first.From, first.To));
        Assert.False(Source.CaughtUp(first, Noon));
    }

    [Fact]
    public void Each_read_starts_a_little_before_where_the_last_one_ended()
    {
        var texts = Source.New(Source.Texts).Read(new Window(Noon.AddDays(-1), Noon.AddMinutes(-5)), Noon.AddMinutes(-5));
        var calls = Source.New(Source.Calls).Read(new Window(Noon.AddDays(-1), Noon.AddMinutes(-5)), Noon.AddMinutes(-5));

        Assert.Equal(new Window(Noon.AddMinutes(-65), Noon), texts.Next(Noon));
        Assert.Equal(new Window(Noon.AddMinutes(-5).AddHours(-6), Noon), calls.Next(Noon));
        Assert.True(Source.CaughtUp(texts.Next(Noon), Noon));
    }

    [Fact]
    public void A_read_that_failed_does_not_move_how_far_we_have_read()
    {
        var read = Source.New(Source.Texts).Read(new Window(Noon.AddDays(-7), Noon), Noon);
        var failed = read.Failed("ringcentral 503", Noon.AddMinutes(5));

        Assert.Equal((Noon, Noon.AddMinutes(5), "ringcentral 503"), (failed.ReadThrough!.Value, failed.LastRunAt!.Value, failed.LastFailure));
        Assert.Null(failed.Read(new Window(Noon, Noon.AddMinutes(10)), Noon.AddMinutes(10)).LastFailure);
    }
}
