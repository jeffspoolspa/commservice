using Application.Ingesting;
using Domain.Communications;
using Domain.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Application.Tests;

/// <summary>Reading a provider's history into the ledger: once each, in windows, from where the last read ended.</summary>
public class IngestionTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class Bench
    {
        public MemoryLedger Ledger { get; } = new();
        public MemorySources Sources { get; } = new();
        public History History { get; } = new();
        public MemorySuppressions Suppressions { get; } = new();
        public Clock Clock { get; } = new(Noon);
        public Ingestion Ingestion => new(Ledger, Sources, Suppressions, History, History, Clock, NullLogger<Ingestion>.Instance);

        /// <summary>As if a read ended ten minutes ago, so the next read is one window.</summary>
        public Bench Current()
        {
            foreach (var key in new[] { Source.Texts, Source.Calls })
                Sources.Held[key] = Source.New(key).Read(new Window(Noon.AddDays(-1), Noon.AddMinutes(-10)), Noon.AddMinutes(-10));
            return this;
        }
    }

    private static TextSeen In(string id, DateTimeOffset at) => new(id, Direction.Inbound, "+19125550142", "+19125550100", "Thanks!", at, TextDelivery.Received);

    [Fact]
    public async Task The_first_read_walks_three_months_in_weeks_and_ends_at_the_present()
    {
        var bench = new Bench();

        var report = await bench.Ingestion.Texts(default);

        Assert.Equal(Noon.AddDays(-90), bench.History.Asked[0].From);
        Assert.Equal(Noon, bench.History.Asked[^1].To);
        Assert.All(bench.History.Asked, w => Assert.True(w.To - w.From <= Source.MaxWindow));
        // Each window starts inside the one before it: nothing between them is skipped.
        Assert.All(bench.History.Asked.Zip(bench.History.Asked.Skip(1)), pair => Assert.True(pair.Second.From < pair.First.To));
        Assert.Equal((Noon, (string?)null), (report.ReadThrough!.Value, report.Failure));
        Assert.Equal(Noon, bench.Sources.Held[Source.Texts].ReadThrough);
    }

    [Fact]
    public async Task What_is_seen_twice_is_held_once()
    {
        var bench = new Bench().Current();
        bench.History.Texts = _ => [In("1", Noon.AddMinutes(-30)), In("2", Noon.AddMinutes(-20))];

        var first = await bench.Ingestion.Texts(default);
        var again = await bench.Ingestion.Texts(default);

        Assert.Equal((2, 2, 0), (first.Seen, first.Added, first.Changed));
        Assert.Equal((2, 0, 0), (again.Seen, again.Added, again.Changed));
        Assert.Equal(2, bench.Ledger.Held.Count);
        Assert.All(bench.Ledger.Held, c => Assert.Equal(Status.Received, c.Status));
    }

    [Fact]
    public async Task A_text_we_sent_is_found_again_and_only_its_delivery_moves()
    {
        var bench = new Bench().Current();
        var origin = new Origin("billing-app", "k1", "h", "pat", null);
        var ours = Outbound.Text(Guid.NewGuid(), origin, Purpose.Transactional, Book.Senders, "9125550142", "On our way.", [], Noon.AddMinutes(-30))
            .Settled(new ProviderAnswer(ProviderOutcome.Accepted, "501"), Noon.AddMinutes(-30));
        bench.Ledger.Held.Add(ours);
        bench.History.Texts = _ => [new TextSeen("501", Direction.Outbound, "+19125550100", "+19125550142", "On our way.",
            Noon.AddMinutes(-30), TextDelivery.Delivered, Noon.AddMinutes(-29))];

        var report = await bench.Ingestion.Texts(default);

        var held = Assert.Single(bench.Ledger.Held);
        Assert.Equal((0, 1), (report.Added, report.Changed));
        Assert.Equal((ours.Id, Status.Delivered, Noon.AddMinutes(-29), origin), (held.Id, held.Status, held.DeliveredAt!.Value, held.Origin));
    }

    [Fact]
    public async Task A_text_of_ours_too_new_to_have_settled_waits_for_the_next_read()
    {
        var bench = new Bench().Current();
        bench.History.Texts = _ => [new TextSeen("502", Direction.Outbound, "+19125550100", "+19125550142", "Hi", Noon.AddSeconds(-20), TextDelivery.Sent)];

        Assert.Equal(0, (await bench.Ingestion.Texts(default)).Added);
        bench.Clock.Now = Noon.AddMinutes(5);
        Assert.Equal(1, (await bench.Ingestion.Texts(default)).Added);
    }

    [Fact]
    public async Task A_read_that_fails_does_not_count_its_window_as_read_and_reads_it_again()
    {
        var bench = new Bench().Current();
        var before = bench.Sources.Held[Source.Texts].ReadThrough;
        bench.History.Texts = _ => Broken();

        var report = await bench.Ingestion.Texts(default);

        Assert.Equal((0, "ringcentral 503 reading /x"), (report.Added, report.Failure));
        Assert.Equal((before, "ringcentral 503 reading /x"), (bench.Sources.Held[Source.Texts].ReadThrough, bench.Sources.Held[Source.Texts].LastFailure));

        bench.History.Texts = _ => [In("1", Noon.AddMinutes(-30)), In("2", Noon.AddMinutes(-20))];
        var next = await bench.Ingestion.Texts(default);
        Assert.Equal(bench.History.Asked[0], bench.History.Asked[1]);
        Assert.Equal((2, (string?)null, (string?)null), (next.Added, next.Failure, bench.Sources.Held[Source.Texts].LastFailure));

        static IEnumerable<TextSeen> Broken()
        {
            yield return In("1", Noon.AddMinutes(-30));
            throw new InvalidOperationException("ringcentral 503 reading /x");
        }
    }

    [Fact]
    public async Task Calls_are_held_once_and_a_recording_that_arrives_later_is_added_to_the_call()
    {
        var bench = new Bench().Current();
        var call = new CallSeen("c-1", Direction.Inbound, "+19125550142", "+19125550100", Noon.AddHours(-1), 125, "Accepted");
        bench.History.Calls = _ => [call];
        await bench.Ingestion.Calls(default);

        bench.History.Calls = _ => [call with { RecordingId = "rec-9" }];
        var report = await bench.Ingestion.Calls(default);

        var held = Assert.Single(bench.Ledger.Held);
        Assert.Equal((0, 1), (report.Added, report.Changed));
        Assert.Equal((Channel.Call, Status.Answered, new CallContent(125, "Accepted", "rec-9")), (held.Channel, held.Status, (CallContent)held.Content));
        // The call log is read on its own cursor.
        Assert.Equal(Noon, bench.Sources.Held[Source.Calls].ReadThrough);
        Assert.Equal(Noon.AddMinutes(-10), bench.Sources.Held[Source.Texts].ReadThrough);
    }

    [Fact]
    public async Task A_stop_reply_suppresses_the_number_and_a_later_start_lifts_it_whatever_order_they_are_read_in()
    {
        var bench = new Bench().Current();
        // Newest first, as a provider may answer.
        bench.History.Texts = _ => [
            In("3", Noon.AddMinutes(-30)) with { From = "+19125550177", Body = "stop" },
            In("2", Noon.AddMinutes(-20)) with { Body = "START" },
            In("1", Noon.AddMinutes(-40)) with { Body = "Stop." }];

        await bench.Ingestion.Texts(default);
        // Read again: a STOP already held suppresses nobody anew.
        await bench.Ingestion.Texts(default);

        var held = Assert.Single(bench.Suppressions.Held);
        Assert.Equal(("+19125550177", Domain.Suppressions.Scope.All, Domain.Suppressions.Causes.StopReply, Noon.AddMinutes(-30)),
            (held.ContactPoint, held.Scope, held.Cause, held.At));
        Assert.NotNull(held.Communication);
    }

    [Fact]
    public async Task A_call_we_placed_is_found_in_the_log_and_becomes_how_it_went()
    {
        var bench = new Bench().Current();
        var origin = new Origin("billing-app", "c1", "h", "pat", "callback");
        var placed = Outbound.Call(Guid.NewGuid(), origin, Purpose.Transactional, Book.Senders, "9125550142", null, [], Noon.AddMinutes(-30))
            .Settled(new ProviderAnswer(ProviderOutcome.Accepted, "ringout:77"), Noon.AddMinutes(-30));
        bench.Ledger.Held.Add(placed);
        var logged = new CallSeen("L-1", Direction.Outbound, "+19125550100", "+19125550142", Noon.AddMinutes(-29), 240, "Call connected");
        // Another call to the same number an hour before we asked is not ours.
        bench.History.Calls = _ => [logged, logged with { ProviderId = "L-0", StartedAt = Noon.AddMinutes(-95) }];

        var report = await bench.Ingestion.Calls(default);
        var again = await bench.Ingestion.Calls(default);

        Assert.Equal((1, 1), (report.Added, report.Changed));
        Assert.Equal((0, 0), (again.Added, again.Changed));
        Assert.Equal(2, bench.Ledger.Held.Count);
        var ours = bench.Ledger.Held.Single(c => c.Id == placed.Id);
        Assert.Equal((Status.Answered, "L-1", origin, new CallContent(240, "Call connected", null, "+19125550111")),
            (ours.Status, ours.ProviderId, ours.Origin, (CallContent)ours.Content));
        Assert.Null(bench.Ledger.Held.Single(c => c.ProviderId == "L-0").Origin);
    }
}
