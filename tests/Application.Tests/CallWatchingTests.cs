using Application.Abstractions;
using Application.Calling;
using Domain.Communications;
using Providers;

namespace Application.Tests;

public class CallWatchingTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static Communication Placed(string ringout, DateTimeOffset? at = null) =>
        Outbound.Call(Guid.NewGuid(), new Origin("billing-app", ringout, "h", "pat", null), Purpose.Transactional, Book.Senders,
                "9125550142", null, [], at ?? Noon)
            .Settled(new ProviderAnswer(ProviderOutcome.Accepted, ringout), at ?? Noon);

    private static (CallWatching Watching, MemoryLedger Ledger, Provider Carrier) Bench()
    {
        var (ledger, carrier) = (new MemoryLedger(), new Provider());
        return (new CallWatching(ledger, carrier, new Clock(Noon.AddMinutes(1))), ledger, carrier);
    }

    private static CallProgress? Progress(MemoryLedger ledger, Communication call) =>
        ((CallContent)ledger.Held.Single(c => c.Id == call.Id).Content).Progress;

    [Fact]
    public async Task A_placed_call_is_followed_as_it_rings_connects_and_ends()
    {
        var (watching, ledger, carrier) = Bench();
        var call = Placed("ringout:1");
        ledger.Held.Add(call);

        foreach (var (said, held, still) in new[]
                 {
                     (new CallProgressSeen(CallProgress.RingingFirst), CallProgress.RingingFirst, 1),
                     (new CallProgressSeen(CallProgress.RingingTo), CallProgress.RingingTo, 1),
                     (new CallProgressSeen(CallProgress.Connected), CallProgress.Connected, 1),
                     (new CallProgressSeen(CallProgress.Connected), CallProgress.Connected, 1),
                     (new CallProgressSeen(CallProgress.Ended), CallProgress.Ended, 0),
                 })
        {
            carrier.Progresses["ringout:1"] = said;
            Assert.Equal(still, await watching.Run(default));
            Assert.Equal(held, Progress(ledger, call));
            Assert.Equal(Status.Sent, ledger.Held.Single().Status);
        }
        // Over: it is asked about no more.
        var asked = carrier.AskedProgress.Count;
        Assert.Equal(0, await watching.Run(default));
        Assert.Equal(asked, carrier.AskedProgress.Count);
    }

    [Fact]
    public async Task When_the_carrier_cannot_say_the_call_stays_as_it_was_and_is_asked_about_again()
    {
        var (watching, ledger, carrier) = Bench();
        var call = Placed("ringout:1");
        ledger.Held.Add(call);

        Assert.Equal(1, await watching.Run(default));
        Assert.Equal(1, await watching.Run(default));
        Assert.Null(Progress(ledger, call));
        Assert.Equal(2, carrier.AskedProgress.Count);
    }

    [Fact]
    public async Task A_call_whose_progress_the_carrier_no_longer_keeps_is_left_where_it_was_and_not_called_over()
    {
        var (watching, ledger, carrier) = Bench();
        var call = Placed("ringout:1");
        ledger.Held.Add(call);
        carrier.Progresses["ringout:1"] = new(CallProgress.Connected);
        Assert.Equal(1, await watching.Run(default));

        carrier.Progresses["ringout:1"] = CallProgressSeen.NoLongerKept;
        Assert.Equal(0, await watching.Run(default));
        Assert.Equal(0, await watching.Run(default));
        Assert.Equal(CallProgress.Connected, Progress(ledger, call));
        Assert.Equal(2, carrier.AskedProgress.Count);
    }

    [Fact]
    public async Task Only_calls_we_placed_lately_that_have_no_outcome_are_followed()
    {
        var (watching, ledger, carrier) = Bench();
        var old = Placed("ringout:old", Noon.AddHours(-5));
        var settled = Placed("ringout:done") with { Status = Status.Answered };
        ledger.Held.AddRange([old, settled]);

        Assert.Equal(0, await watching.Run(default));
        Assert.Empty(carrier.AskedProgress);
    }

    [Theory]
    [InlineData("InProgress", "InProgress", "InProgress", CallProgress.RingingFirst, null)]
    [InlineData("Success", "InProgress", "InProgress", CallProgress.RingingTo, null)]
    [InlineData("Success", "Success", "Success", CallProgress.Connected, null)]
    [InlineData("Finished", "Finished", "Success", CallProgress.Ended, null)]
    [InlineData("Success", "Busy", "CannotReach", CallProgress.Ended, "Busy")]
    [InlineData("NoAnswer", "InProgress", "InProgress", CallProgress.Ended, "NoAnswer")]
    [InlineData("Success", "Rejected", "InProgress", CallProgress.Ended, "Rejected")]
    public void The_two_phones_statuses_are_read_in_our_words(string first, string to, string whole, CallProgress progress, string? word) =>
        Assert.Equal(new CallProgressSeen(progress, word), RingCentralCallCarrier.Progress(first, to, whole));

    [Fact]
    public void What_the_carrier_does_not_know_or_no_longer_keeps_is_not_an_end()
    {
        Assert.Null(RingCentralCallCarrier.Progress("Invalid", "InProgress", "InProgress"));
        Assert.Null(RingCentralCallCarrier.Progress(null, null, null));
        Assert.Equal(CallProgressSeen.NoLongerKept, RingCentralCallCarrier.Progress("NoSessionFound", "NoSessionFound", "InProgress"));
    }

    [Fact]
    public async Task The_carrier_is_asked_by_the_id_it_gave_and_a_status_that_is_gone_is_no_longer_kept()
    {
        var gone = false;
        var wire = new Wire((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/restapi/oauth/token" => Wire.Json(200, """{"access_token":"tok","expires_in":3600}"""),
            "/restapi/v1.0/account/~/extension/~/ring-out/77" => gone ? Wire.Json(404, """{"errorCode":"CMN-102"}""")
                : Wire.Json(200, """{"id":77,"status":{"callStatus":"InProgress","callerStatus":"Success","calleeStatus":"InProgress"}}"""),
            var other => throw new InvalidOperationException(other),
        });
        var options = new Monitor<ProviderOptions>(new() { RingCentral = { ClientId = "id", ClientSecret = "secret", Jwt = "jwt", Server = "https://rc.test" } });
        var carrier = new RingCentralCallCarrier(wire, options, new RingCentralSession(wire, options, new Clock(Noon)));

        Assert.Equal(new CallProgressSeen(CallProgress.RingingTo), await carrier.Progress("ringout:77", default));
        gone = true;
        Assert.Equal(CallProgressSeen.NoLongerKept, await carrier.Progress("ringout:77", default));
        Assert.Equal(CallProgressSeen.NoLongerKept, await carrier.Progress("outbox:file", default));
    }
}
