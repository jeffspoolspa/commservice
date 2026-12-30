using Application.Abstractions;
using Domain.Communications;
using Domain.Contacts;
using Domain.Senders;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Tests;

/// <summary>The ledger on a real Postgres. Runs when COMMS_TEST_DATABASE names one (a scratch database: the tests
/// migrate it and write to it); without it every test here returns at once.</summary>
public class PostgresLedgerTests
{
    private static readonly string? Connection = Environment.GetEnvironmentVariable("COMMS_TEST_DATABASE");
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly SenderBook Senders = new(
        new EmailSender("billing@example.com", "The Family", "billing@example.com", ["billing@example.com"]), null, "+19125550100");

    private sealed class Factory(string connection) : IDbContextFactory<LedgerDb>
    {
        public LedgerDb CreateDbContext() => new(new DbContextOptionsBuilder<LedgerDb>()
            // As the service configures it: retrying, so a write the retry strategy refuses is caught here.
            .UseNpgsql(connection, npgsql => npgsql.MigrationsHistoryTable(LedgerDb.MigrationsTable, LedgerDb.Schema).EnableRetryOnFailure()).Options);
    }

    private static async Task<PostgresLedger?> Ledger()
    {
        if (string.IsNullOrWhiteSpace(Connection)) return null;
        var factory = new Factory(Connection);
        await using var db = factory.CreateDbContext();
        await db.Database.MigrateAsync();
        return new PostgresLedger(factory);
    }

    /// <summary>Each test its own caller, so runs never meet.</summary>
    private static Origin Origin(string caller, string key, string hash = "h") => new(caller, key, hash, "tester", "test");

    private static Communication Text(string caller, string key, DateTimeOffset at, string to = "9125550142", params Reference[] references) =>
        Outbound.Text(Guid.CreateVersion7(at), Origin(caller, key), Purpose.Transactional, Senders, to, "See you Tuesday.", references, at);

    [Fact]
    public async Task A_communication_is_kept_whole_and_read_back_the_same()
    {
        if (await Ledger() is not { } ledger) return;
        var caller = $"t-{Guid.NewGuid():N}";
        var email = Outbound.Email(Guid.CreateVersion7(Noon), Origin(caller, "k1"), Purpose.Transactional, Senders, "Pat@Example.com",
            "Your invoice", "<p>Hi</p>", "Hi", [EmailAddress.Parse("sam@example.com").Value],
            [Reference.Of("invoice", "INV-1").Value, Reference.Of("account", "A-1").Value], Noon);

        Assert.Null(await ledger.Begin(email, default));
        var read = (await ledger.Find(email.Id, default))!;

        Assert.Equal((email.Id, Channel.Email, Direction.Outbound, Purpose.Transactional, Status.Requested, "billing@example.com", "pat@example.com"),
            (read.Id, read.Channel, read.Direction, read.Purpose, read.Status, read.From, read.To));
        var content = (EmailContent)read.Content;
        Assert.Equal(("Your invoice", "<p>Hi</p>", "Hi", "billing@example.com", "The Family"),
            (content.Subject, content.Html, content.Text, content.ReplyTo, content.FromName));
        Assert.Equal(["sam@example.com"], content.Cc);
        Assert.Equal(["billing@example.com"], content.Bcc);
        Assert.Equal(["account:A-1", "invoice:INV-1"], read.References.Select(r => r.ToString()));
        Assert.Equal(email.Origin, read.Origin);
        Assert.Equal((email.OccurredAt, email.AttemptedAt), (read.OccurredAt, read.AttemptedAt));
        Assert.Null(await ledger.Find(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task The_second_begin_under_a_key_records_nothing_and_returns_the_first()
    {
        if (await Ledger() is not { } ledger) return;
        var caller = $"t-{Guid.NewGuid():N}";
        var first = Text(caller, "k1", Noon);
        var twin = Text(caller, "k1", Noon.AddSeconds(1));

        Assert.Null(await ledger.Begin(first, default));
        Assert.Equal(first.Id, (await ledger.Begin(twin, default))!.Id);
        Assert.Null(await ledger.Find(twin.Id, default));
        // Another caller's same key is its own.
        Assert.Null(await ledger.Begin(Text($"{caller}-b", "k1", Noon), default));
    }

    [Fact]
    public async Task Two_begins_at_once_under_one_key_record_one()
    {
        if (await Ledger() is not { } ledger) return;
        var caller = $"t-{Guid.NewGuid():N}";
        var held = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => ledger.Begin(Text(caller, "k1", Noon.AddSeconds(i)), default)));
        Assert.Single(held, h => h is null);
        Assert.Single(held.Where(h => h is not null).Select(h => h!.Id).Distinct());
    }

    [Fact]
    public async Task A_swap_moves_only_a_record_still_as_the_mover_saw_it()
    {
        if (await Ledger() is not { } ledger) return;
        var requested = Text($"t-{Guid.NewGuid():N}", "k1", Noon);
        await ledger.Begin(requested, default);
        var sent = requested.Settled(new ProviderAnswer(ProviderOutcome.Accepted, $"rc-{Guid.NewGuid():N}"), Noon.AddSeconds(2));

        Assert.True(await ledger.Swap(requested, sent, default));
        Assert.False(await ledger.Swap(requested, requested.Settled(new ProviderAnswer(ProviderOutcome.Refused), Noon), default));

        var read = (await ledger.Find(requested.Id, default))!;
        Assert.Equal((Status.Sent, sent.ProviderId, sent.SentAt), (read.Status, read.ProviderId, read.SentAt));
    }

    [Fact]
    public async Task A_failure_keeps_its_code_and_the_providers_words_and_a_restart_clears_them()
    {
        if (await Ledger() is not { } ledger) return;
        var requested = Text($"t-{Guid.NewGuid():N}", "k1", Noon);
        await ledger.Begin(requested, default);
        var failed = requested.Settled(new ProviderAnswer(ProviderOutcome.NotTaken, null, "ringcentral 429: slow down"), Noon);
        await ledger.Swap(requested, failed, default);

        var read = (await ledger.Find(requested.Id, default))!;
        Assert.Equal(new Failure(Failure.ProviderNotTaken, "ringcentral 429: slow down"), read.Failure);

        var restarted = read.Restarted(Noon.AddMinutes(1));
        Assert.True(await ledger.Swap(read, restarted, default));
        // The same restart from the stale copy loses.
        Assert.False(await ledger.Swap(read, restarted, default));
        var again = (await ledger.Find(requested.Id, default))!;
        Assert.Equal((Status.Requested, Noon.AddMinutes(1)), (again.Status, again.AttemptedAt));
        Assert.Null(again.Failure);
    }

    [Fact]
    public async Task The_same_provider_id_is_one_communication()
    {
        if (await Ledger() is not { } ledger) return;
        var caller = $"t-{Guid.NewGuid():N}";
        var (one, two) = (Text(caller, "k1", Noon), Text(caller, "k2", Noon));
        await ledger.Begin(one, default);
        await ledger.Begin(two, default);
        var answer = new ProviderAnswer(ProviderOutcome.Accepted, $"rc-{Guid.NewGuid():N}");

        Assert.True(await ledger.Swap(one, one.Settled(answer, Noon), default));
        await Assert.ThrowsAnyAsync<Exception>(() => ledger.Swap(two, two.Settled(answer, Noon), default));
    }

    [Fact]
    public async Task Search_finds_by_contact_point_and_reference_newest_first_in_pages()
    {
        if (await Ledger() is not { } ledger) return;
        var caller = $"t-{Guid.NewGuid():N}";
        // A number of this run's own, so earlier runs' rows are not in the way.
        var number = $"912{Random.Shared.Next(200, 999)}{Random.Shared.Next(1000, 9999)}";
        var to = PhoneNumber.Parse(number).Value.Value;
        var visit = Reference.Of("visit", $"E-{Guid.NewGuid():N}").Value;
        // Five to the number; the middle three share one moment, so only arrival order separates them.
        DateTimeOffset[] times = [Noon, Noon.AddMinutes(1), Noon.AddMinutes(1), Noon.AddMinutes(1), Noon.AddMinutes(2)];
        var texts = new List<Communication>();
        for (var i = 0; i < times.Length; i++)
        {
            var text = i == 4 ? Text(caller, $"k{i}", times[i], number, visit) : Text(caller, $"k{i}", times[i], number);
            texts.Add(text);
            await ledger.Begin(text, default);
        }
        await ledger.Begin(Text(caller, "other", Noon, "9125550199", visit), default);

        CommunicationQuery byNumber = new(to, null, null, null, null, null, null, 2);
        var first = await ledger.Search(byNumber, default);
        var second = await ledger.Search(byNumber with { Cursor = first.Next }, default);
        var third = await ledger.Search(byNumber with { Cursor = second.Next }, default);

        Guid[] paged = [.. first.Communications.Concat(second.Communications).Concat(third.Communications).Select(c => c.Id)];
        Assert.Equal([texts[4].Id, texts[3].Id, texts[2].Id, texts[1].Id, texts[0].Id], paged);
        Assert.NotNull(first.Next);
        Assert.NotNull(second.Next);
        Assert.Null(third.Next);

        var byVisit = await ledger.Search(new(null, visit, null, null, null, null, null, 50), default);
        Assert.Equal(2, byVisit.Communications.Count);
        var both = await ledger.Search(new(to, visit, null, null, null, null, null, 50), default);
        Assert.Equal(texts[4].Id, Assert.Single(both.Communications).Id);
        Assert.Equal("visit", Assert.Single(both.Communications[0].References).Kind);

        Assert.Empty((await ledger.Search(byNumber with { Channel = Channel.Email }, default)).Communications);
        Assert.Empty((await ledger.Search(byNumber with { Direction = Direction.Inbound }, default)).Communications);
        Assert.Equal(4, (await ledger.Search(byNumber with { Since = Noon.AddMinutes(1), Limit = 50 }, default)).Communications.Count);
        Assert.Single((await ledger.Search(byNumber with { Until = Noon.AddMinutes(1), Limit = 50 }, default)).Communications);
        // A cursor we did not make starts from the top.
        Assert.Equal(2, (await ledger.Search(byNumber with { Cursor = "nonsense" }, default)).Communications.Count);
    }

    [Fact]
    public async Task What_was_seen_at_a_provider_is_held_once_and_found_by_its_provider_id()
    {
        if (await Ledger() is not { } ledger) return;
        var providerId = $"seen-{Guid.NewGuid():N}";
        var seen = new TextSeen(providerId, Direction.Inbound, "+19125550142", "+19125550100", "Thanks!", Noon, TextDelivery.Received);

        Assert.True(await ledger.Add(Observed.Text(Guid.CreateVersion7(Noon), seen), default));
        Assert.False(await ledger.Add(Observed.Text(Guid.CreateVersion7(Noon), seen), default));

        var held = (await ledger.FindByProvider(Outbound.RingCentral, providerId, default))!;
        Assert.Equal((Channel.Text, Direction.Inbound, Status.Received, "+19125550142", Noon), (held.Channel, held.Direction, held.Status, held.From, held.OccurredAt));
        Assert.Null(held.Origin);
        Assert.Null(held.Purpose);
        Assert.Equal("Thanks!", ((TextContent)held.Content).Body);
        Assert.Null(await ledger.FindByProvider(Outbound.RingCentral, $"{providerId}-x", default));
    }

    [Fact]
    public async Task A_call_is_kept_with_how_it_went_and_takes_a_recording_later()
    {
        if (await Ledger() is not { } ledger) return;
        var providerId = $"call-{Guid.NewGuid():N}";
        var seen = new CallSeen(providerId, Direction.Inbound, "+19125550142", "ext:101", Noon, 125, "Accepted");
        var call = Observed.Call(Guid.CreateVersion7(Noon), seen);
        Assert.True(await ledger.Add(call, default));

        var held = (await ledger.FindByProvider(Outbound.RingCentral, providerId, default))!;
        Assert.Equal((Channel.Call, Status.Answered, new CallContent(125, "Accepted", null), "ext:101"),
            (held.Channel, held.Status, (CallContent)held.Content, held.To));

        Assert.True(await ledger.Swap(held, Observed.Call(held, seen with { RecordingId = "rec-9" })!, default));
        Assert.Equal("rec-9", ((CallContent)(await ledger.Find(call.Id, default))!.Content).RecordingId);
    }

    [Fact]
    public async Task A_search_by_number_finds_texts_and_calls_in_either_direction_newest_first()
    {
        if (await Ledger() is not { } ledger) return;
        // A number of this run's own, so earlier runs are not in the answer.
        var number = $"+1912{Random.Shared.Next(2000000, 9999999)}";
        var tag = Guid.NewGuid().ToString("N");
        await ledger.Add(Observed.Text(Guid.CreateVersion7(Noon), new TextSeen($"a-{tag}", Direction.Inbound, number, "+19125550100", "in", Noon, TextDelivery.Received)), default);
        await ledger.Add(Observed.Text(Guid.CreateVersion7(Noon), new TextSeen($"b-{tag}", Direction.Outbound, "+19125550100", number, "out", Noon.AddMinutes(1), TextDelivery.Delivered)), default);
        await ledger.Add(Observed.Call(Guid.CreateVersion7(Noon), new CallSeen($"c-{tag}", Direction.Inbound, number, "+19125550100", Noon.AddMinutes(2), 10, "Missed")), default);

        var all = await ledger.Search(new CommunicationQuery(number, null, null, null, null, null, null, 10), default);
        var calls = await ledger.Search(new CommunicationQuery(number, null, Channel.Call, null, null, null, null, 10), default);

        Assert.Equal([Status.Missed, Status.Delivered, Status.Received], all.Communications.Select(c => c.Status));
        Assert.Equal(Channel.Call, Assert.Single(calls.Communications).Channel);
    }

    [Fact]
    public async Task How_far_a_history_was_read_is_kept()
    {
        if (string.IsNullOrWhiteSpace(Connection) || await Ledger() is null) return;
        var sources = new PostgresSources(new Factory(Connection));
        var key = $"test:{Guid.NewGuid():N}";

        Assert.Null((await sources.Get(key, default)).ReadThrough);
        await sources.Save(Domain.Sources.Source.New(key).Read(new Domain.Sources.Window(Noon.AddDays(-7), Noon), Noon), default);
        await sources.Save((await sources.Get(key, default)).Failed("ringcentral 503", Noon.AddMinutes(5)), default);

        var held = await sources.Get(key, default);
        Assert.Equal((Noon, Noon.AddMinutes(5), "ringcentral 503"), (held.ReadThrough!.Value, held.LastRunAt!.Value, held.LastFailure));
    }

    [Fact]
    public async Task One_suppression_is_in_force_per_contact_point_and_scope_and_a_lifted_one_can_be_made_again()
    {
        if (string.IsNullOrWhiteSpace(Connection) || await Ledger() is null) return;
        var suppressions = new PostgresSuppressions(new Factory(Connection));
        var point = $"{Guid.NewGuid():N}@example.com";
        var all = new Domain.Suppressions.Suppression(point, Domain.Suppressions.Scope.All, "bounce", Noon, null, "why");

        Assert.True(await suppressions.Add(all, default));
        Assert.False(await suppressions.Add(all with { Cause = "complaint" }, default));
        Assert.True(await suppressions.Add(all with { Scope = Domain.Suppressions.Scope.Marketing, Cause = "unsubscribe" }, default));
        Assert.Equal([all, all with { Scope = Domain.Suppressions.Scope.Marketing, Cause = "unsubscribe" }], await suppressions.Active(point, default));

        Assert.Equal(2, await suppressions.Lift(point, Noon.AddDays(1), default));
        Assert.Empty(await suppressions.Active(point, default));
        Assert.True(await suppressions.Add(all, default));
    }

    [Fact]
    public async Task A_placed_call_is_kept_with_the_phone_rung_first_and_found_while_it_has_no_outcome()
    {
        if (await Ledger() is not { } ledger) return;
        var caller = $"t-{Guid.NewGuid():N}";
        var to = $"+1912{Random.Shared.Next(2000000, 9999999)}";
        var book = Senders with { RingFirst = "+19125550111" };
        var placed = Outbound.Call(Guid.CreateVersion7(Noon), Origin(caller, "c1"), Purpose.Transactional, book, to, null, [], Noon);
        Assert.Null(await ledger.Begin(placed, default));
        Assert.Empty(await ledger.PlacedCalls(to, Noon.AddMinutes(-10), default));     // still only requested

        var ringing = placed.Settled(new ProviderAnswer(ProviderOutcome.Accepted, $"ringout:{Guid.NewGuid():N}"), Noon);
        Assert.True(await ledger.Swap(placed, ringing, default));
        var found = Assert.Single(await ledger.PlacedCalls(to, Noon.AddMinutes(-10), default));
        Assert.Equal((placed.Id, new CallContent(0, null, null, "+19125550111")), (found.Id, (CallContent)found.Content));
        Assert.Empty(await ledger.PlacedCalls(to, Noon.AddMinutes(1), default));

        // Its progress is kept as it moves, and it stays the placed call the log will be matched to.
        Assert.Contains(await ledger.CallsUnderWay(Noon.AddMinutes(-10), default), c => c.Id == placed.Id);
        Assert.True(await ledger.Swap(found, found.Progressed(CallProgress.Connected, null)!, default));
        found = Assert.Single(await ledger.PlacedCalls(to, Noon.AddMinutes(-10), default));
        Assert.Equal(CallProgress.Connected, ((CallContent)found.Content).Progress);
        Assert.Contains(await ledger.CallsUnderWay(Noon.AddMinutes(-10), default), c => c.Id == placed.Id);

        var logId = $"L-{Guid.NewGuid():N}";
        Assert.True(await ledger.Swap(found, Observed.Placed(found, new CallSeen(logId, Direction.Outbound, "+19125550100", to, Noon.AddMinutes(1), 90, "Call connected")), default));
        Assert.Empty(await ledger.PlacedCalls(to, Noon.AddMinutes(-10), default));
        var went = (await ledger.FindByProvider(Outbound.RingCentral, logId, default))!;
        Assert.Equal((placed.Id, Status.Answered, new CallContent(90, "Call connected", null, "+19125550111", CallProgress.Ended)), (went.Id, went.Status, (CallContent)went.Content));
        Assert.DoesNotContain(await ledger.CallsUnderWay(Noon.AddMinutes(-10), default), c => c.Id == placed.Id);
    }

    [Fact]
    public async Task Mail_is_kept_whole_found_by_either_address_and_our_sends_to_an_address_are_found_by_time()
    {
        if (await Ledger() is not { } ledger) return;
        var customer = $"{Guid.NewGuid():N}@example.com";
        var mail = Observed.Mail(Guid.CreateVersion7(Noon), new MailSeen($"g-{Guid.NewGuid():N}", false, customer, "Pat", ["inbox@example.com"], ["sam@example.com"],
            "Question", "<p>Hi</p>", "Hi", Noon, new("<b@x>", ["<a@x>"])), new HashSet<string>());
        Assert.True(await ledger.Add(mail, default));
        var sent = Outbound.Email(Guid.CreateVersion7(Noon), Origin($"t-{Guid.NewGuid():N}", "k1"), Purpose.Transactional, Senders, customer,
            "Your invoice", "<p>Hi</p>", null, [], [], Noon.AddMinutes(5));
        Assert.Null(await ledger.Begin(sent, default));

        var held = (await ledger.FindByProvider(Outbound.Gmail, mail.ProviderId!, default))!;
        Assert.Equal((Direction.Inbound, Status.Received, customer, "inbox@example.com", (EmailContent)mail.Content with { Cc = [], Bcc = [], Thread = null }),
            (held.Direction, held.Status, held.From, held.To, (EmailContent)held.Content with { Cc = [], Bcc = [], Thread = null }));
        Assert.Equal("<b@x>", ((EmailContent)held.Content).Thread!.MessageId);
        Assert.Equal(["<a@x>"], ((EmailContent)held.Content).Thread!.Answers);
        Assert.Null(((EmailContent)(await ledger.Find(sent.Id, default))!.Content).Thread);
        Assert.Equal(["sam@example.com"], ((EmailContent)held.Content).Cc);

        var found = await ledger.Search(new CommunicationQuery(customer, null, Channel.Email, null, null, null, null, 10), default);
        Assert.Equal([sent.Id, mail.Id], found.Communications.Select(c => c.Id));
        Assert.Equal(sent.Id, Assert.Single(await ledger.SentEmails(customer, Noon, Noon.AddMinutes(10), default)).Id);
        Assert.Empty(await ledger.SentEmails(customer, Noon.AddMinutes(6), Noon.AddMinutes(10), default));
    }

    [Fact]
    public async Task A_call_waits_for_its_digest_once_it_has_a_transcript_and_both_are_read_back_whole()
    {
        if (await Ledger() is not { } ledger) return;
        var factory = new Factory(Connection!);
        var (transcripts, digests) = (new PostgresTranscripts(factory), new PostgresDigests(factory));
        // Far in the future, so this call is the newest waiting whatever else the database holds.
        var at = DateTimeOffset.UtcNow.AddYears(50);
        var call = Observed.Call(Guid.CreateVersion7(at), new CallSeen($"d-{Guid.NewGuid():N}", Direction.Inbound, "+19125550142", "+19125550100", at, 60, "Accepted", "rec-1"))!;
        await ledger.Add(call, default);
        const int version = 987_654;

        Assert.DoesNotContain(await digests.Waiting(5, 3, version, default), w => w.Communication == call.Id);

        List<Turn> turns = [new("A", "Hi.", 0, 1.5), new("B (part 2)", "Hello.", null, null)];
        await transcripts.Save(new TranscriptHeld(call.Id, "Speaker A: Hi.", "m", Noon, null, 1, turns), default);
        Assert.Equal(turns, (await transcripts.Find(call.Id, default))!.Turns);
        Assert.Equal((call.Id, Direction.Inbound, "Speaker A: Hi."), (await digests.Waiting(1, 3, version, default)).Single());

        var digest = new Digest("About a pump.", ["repair"], [new("A", Side.Us, "Sam"), new("B (part 2)", Side.Customer, null)], Reached.Voicemail, true, "Ring back.");
        await digests.Save(new DigestHeld(call.Id, digest, "r", version, Noon, null, 1), default);

        var held = (await digests.Find(call.Id, default))!;
        Assert.Equal((digest.Summary, digest.Reached, digest.FollowUpNote, version), (held.Digest!.Summary, held.Digest.Reached, held.Digest.FollowUpNote, held.Version));
        Assert.Equal(digest.Speakers, held.Digest.Speakers);
        Assert.DoesNotContain(await digests.Waiting(5, 3, version, default), w => w.Communication == call.Id);
        // Another version: it waits again.
        Assert.Contains(await digests.Waiting(5, 3, version + 1, default), w => w.Communication == call.Id);
    }

    [Fact]
    public async Task A_notice_is_queued_with_the_write_for_each_subscription_that_wants_it_and_not_for_old_history()
    {
        if (await Ledger() is not { } ledger) return;
        var factory = new Factory(Connection!);
        var notices = new PostgresNotices(factory);
        var now = DateTimeOffset.UtcNow;
        var caller = $"t-{Guid.NewGuid():N}";
        var wants = new Domain.Notices.Subscription(Guid.CreateVersion7(now), caller, "https://a.example.com/h", [Domain.Notices.Notice.Received, Domain.Notices.Notice.Transcribed], "whsec_eA==", now);
        var other = new Domain.Notices.Subscription(Guid.CreateVersion7(now), caller, "https://b.example.com/h", [Domain.Notices.Notice.Updated], "whsec_eA==", now);
        await notices.Add(wants, default);
        await notices.Add(other, default);
        Assert.Equal([wants.Id, other.Id], (await notices.Of(caller, default)).Select(s => s.Id));

        var fresh = Observed.Call(Guid.CreateVersion7(now), new CallSeen($"n-{Guid.NewGuid():N}", Direction.Inbound, "+19125550142", "+19125550100", now, 60, "Accepted", "rec-1"))!;
        var old = Observed.Text(Guid.CreateVersion7(now), new TextSeen($"n-{Guid.NewGuid():N}", Direction.Inbound, "+19125550142", "+19125550100", "Hi", now.AddDays(-3), TextDelivery.Received))!;
        await ledger.Add(fresh, default);
        await ledger.Add(old, default);
        await new PostgresTranscripts(factory).Save(new TranscriptHeld(fresh.Id, "Speaker A: Hi.", "m", now, null, 1), default);

        var due = (await notices.Due(1000, now.AddMinutes(1), default)).Where(n => n.Subscription == wants.Id || n.Subscription == other.Id).ToList();
        Assert.Equal([(Domain.Notices.Notice.Received, fresh.Id), (Domain.Notices.Notice.Transcribed, fresh.Id)], due.Select(n => (n.Type, n.Communication)));
        Assert.All(due, n => Assert.Equal((wants.Id, wants.Url, wants.Secret), (n.Subscription, n.Url, n.Secret)));

        await notices.Failed(due[0].Id, 1, now.AddHours(1), "answered 500", default);
        await notices.Delivered(due[1].Id, now, default);
        Assert.DoesNotContain(await notices.Due(1000, now.AddMinutes(1), default), n => n.Subscription == wants.Id);
        Assert.Contains(await notices.Due(1000, now.AddHours(2), default), n => n.Id == due[0].Id && n.Attempts == 1);

        Assert.True(await notices.Remove(caller, wants.Id, now, default));
        Assert.DoesNotContain(await notices.Due(1000, now.AddHours(2), default), n => n.Subscription == wants.Id);
    }

    [Fact]
    public async Task Emails_that_name_one_another_are_found_joined_and_read_by_thread()
    {
        if (await Ledger() is not { } ledger) return;
        var (run, caller) = ($"{Guid.NewGuid():N}", $"t-{Guid.NewGuid():N}");
        Communication Mail(string id, params string[] answers) => Observed.Mail(Guid.CreateVersion7(Noon.AddMinutes(1)),
            new MailSeen($"g-{id}-{run}", false, "pat@example.com", null, ["inbox@example.com"], [], "Re: Hi", null, "Hi", Noon.AddMinutes(1),
                new($"<{id}-{run}@x>", [.. answers.Select(a => $"<{a}-{run}@x>")])), new HashSet<string>());
        var sent = Outbound.Email(Guid.CreateVersion7(Noon), Origin(caller, "k1"), Purpose.Transactional, Senders, "pat@example.com", "Hi", "<p>Hi</p>", null, [], [], Noon);
        Assert.Null(await ledger.Begin(sent, default));
        var (reply, other) = (Mail("reply", "one"), Mail("other"));
        Assert.True(await ledger.Add(reply, default));
        Assert.True(await ledger.Add(other, default));

        // Our email's own id arrives later, and is never taken away by a move that did not know it.
        Assert.True(await ledger.Swap(sent, sent.Named($"<one-{run}@x>")!, default));
        Assert.True(await ledger.Swap(sent, sent.Settled(new ProviderAnswer(ProviderOutcome.Accepted, run), Noon), default));
        var named = (await ledger.Find(sent.Id, default))!;
        Assert.Equal($"<one-{run}@x>", ((EmailContent)named.Content).Thread!.MessageId);

        Assert.Equal(new[] { sent.Id, reply.Id }.Order(), (await ledger.ThreadsWith(((EmailContent)named.Content).Thread!, default)).Order());
        Assert.Equal(new[] { sent.Id, reply.Id }.Order(), (await ledger.ThreadsWith(((EmailContent)reply.Content).Thread!, default)).Order());

        await ledger.Join(sent.Id, [reply.Id], default);
        var page = await ledger.Search(new CommunicationQuery(null, null, null, null, null, null, null, 10, sent.Id), default);
        Assert.Equal([reply.Id, sent.Id], page.Communications.Select(c => c.Id));
        Assert.All(page.Communications, c => Assert.Equal(sent.Id, c.ThreadId));
        Assert.Equal(other.Id, (await ledger.Find(other.Id, default))!.ThreadId);
    }
}
