using Application.Reads;
using Application.Sending;
using Domain.Communications;
using Microsoft.Extensions.Logging.Abstractions;
using SharedKernel;

namespace Application.Tests;

public class SenderTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly MemoryLedger _ledger = new();
    private readonly Provider _provider = new();
    private readonly Clock _clock = new(Noon);
    private readonly MemorySuppressions _suppressions = new();
    private readonly Sender _sender;

    private static readonly SendText Reminder = new("912-555-0142", "See you Tuesday.", Purpose.Transactional,
        Reason: "visit_reminder", References: [new("visit", "E-1")]);
    private static readonly SendEmail Invoice = new("Pat@Example.com", "Your invoice", "<p>Hi</p>", Purpose.Transactional);

    public SenderTests() => _sender = new Sender(_ledger, _suppressions, _provider, _provider, _provider, Book.Senders, _clock, NullLogger<Sender>.Instance);

    [Fact]
    public async Task A_text_is_recorded_sent_and_answered_as_the_communication()
    {
        var sent = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;

        Assert.Equal((Status.Sent, "p-1", "+19125550142", "+19125550100"), (sent.Status, sent.ProviderId, sent.To, sent.From));
        Assert.Equal("visit:E-1", Assert.Single(sent.References).ToString());
        Assert.Equal("billing-app", sent.Origin!.Actor);     // nobody named: the caller is the actor
        Assert.Equal(sent, Assert.Single(_ledger.Held));
    }

    private Communication Arrived(MailThread? thread)
    {
        var mail = Observed.Mail(Guid.NewGuid(), new MailSeen("g-1", false, "pat@example.com", null, ["billing@example.com"], [],
            "A question", null, "Hi", Noon, thread), new HashSet<string>());
        _ledger.Held.Add(mail);
        return mail;
    }

    [Fact]
    public async Task An_email_that_answers_one_we_hold_goes_in_its_thread()
    {
        var mail = Arrived(new("<b@x>", ["<a@x>"]));
        var sent = (await _sender.Email("billing-app", "k1", Invoice with { InReplyTo = mail.Id }, default)).Value;

        Assert.Equal(Status.Sent, sent.Status);
        Assert.Equal(["<a@x>", "<b@x>"], ((EmailContent)Assert.Single(_provider.Asked).Content).Thread!.Answers);
    }

    [Fact]
    public async Task An_answer_to_an_email_whose_id_is_not_known_still_goes_as_a_new_email()
    {
        var mail = Arrived(null);
        await _sender.Email("billing-app", "k1", Invoice with { InReplyTo = mail.Id }, default);
        Assert.Null(((EmailContent)Assert.Single(_provider.Asked).Content).Thread);
    }

    [Fact]
    public async Task An_answer_to_what_is_not_an_email_we_hold_is_refused_and_records_nothing()
    {
        var text = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;
        Assert.Equal("invalid_request", (await _sender.Email("billing-app", "k2", Invoice with { InReplyTo = text.Id }, default)).Error.Code);
        Assert.Equal("invalid_request", (await _sender.Email("billing-app", "k3", Invoice with { InReplyTo = Guid.NewGuid() }, default)).Error.Code);
        Assert.Single(_ledger.Held);
    }

    [Fact]
    public async Task The_same_key_answering_another_email_is_another_send()
    {
        var mail = Arrived(null);
        await _sender.Email("billing-app", "k1", Invoice, default);
        Assert.Equal("idempotency_mismatch", (await _sender.Email("billing-app", "k1", Invoice with { InReplyTo = mail.Id }, default)).Error.Code);
    }

    [Fact]
    public void An_email_that_answers_nothing_keeps_the_hash_it_had_before_answers_so_a_repeat_is_still_a_repeat() =>
        Assert.StartsWith("bd298e5e6d144645141b4601ad8123a04f72c5483", Sender.Hash("email", new SendEmail("pat@example.com", "Your invoice", "<p>Hi</p>", Purpose.Transactional)));

    [Fact]
    public async Task The_same_key_again_answers_from_the_record_and_sends_nothing()
    {
        var first = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;
        var again = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;

        Assert.Equal(first.Id, again.Id);
        Assert.Single(_provider.Asked);
        Assert.Single(_ledger.Held);
    }

    [Fact]
    public async Task The_same_key_from_another_caller_is_another_communication()
    {
        await _sender.Text("billing-app", "k1", Reminder, default);
        await _sender.Text("scheduler", "k1", Reminder, default);
        Assert.Equal(2, _provider.Asked.Count);
    }

    [Fact]
    public async Task The_same_key_with_another_body_is_refused_and_sends_nothing()
    {
        await _sender.Text("billing-app", "k1", Reminder, default);
        var other = await _sender.Text("billing-app", "k1", Reminder with { Body = "See you Wednesday." }, default);

        Assert.Equal("idempotency_mismatch", other.Error.Code);
        Assert.Single(_provider.Asked);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task A_send_without_a_key_is_refused_and_records_nothing(string? key)
    {
        Assert.Equal("idempotency_key_required", (await _sender.Text("billing-app", key!, Reminder, default)).Error.Code);
        Assert.Empty(_ledger.Held);
    }

    [Fact]
    public async Task A_request_that_is_not_a_message_records_nothing()
    {
        Assert.Equal("invalid_request", (await _sender.Text("c", "k1", Reminder with { Body = " " }, default)).Error.Code);
        Assert.Equal("invalid_request", (await _sender.Email("c", "k2", Invoice with { Subject = "" }, default)).Error.Code);
        Assert.Equal("invalid_request", (await _sender.Email("c", "k3", Invoice with { Html = null }, default)).Error.Code);
        Assert.Equal("invalid_request", (await _sender.Email("c", "k4", Invoice with { Cc = ["not an address"] }, default)).Error.Code);
        Assert.Equal(Errors.PurposeRequired, (await _sender.Text("c", "k6", Reminder with { Purpose = null }, default)).Error);
        Assert.Equal(Errors.PurposeRequired, (await _sender.Email("c", "k7", Invoice with { Purpose = null }, default)).Error);
        Assert.Equal("invalid_reference", (await _sender.Text("c", "k5", Reminder with { References = [new("Visit", "1")] }, default)).Error.Code);
        Assert.Empty(_ledger.Held);
        Assert.Empty(_provider.Asked);
    }

    [Fact]
    public async Task A_recipient_that_is_not_one_is_a_recorded_failure_that_names_no_recipient_and_asks_no_provider()
    {
        var refused = (await _sender.Text("billing-app", "k1", Reminder with { To = "555-0142" }, default)).Value;

        Assert.Equal((Status.Failed, Failure.InvalidPhone), (refused.Status, refused.Failure!.Code));
        Assert.Null(refused.Failure.Detail);
        Assert.Empty(_provider.Asked);
        Assert.Equal(refused.Id, Assert.Single(_ledger.Held).Id);
        // And the same key answers the same failure.
        Assert.Equal(refused.Id, (await _sender.Text("billing-app", "k1", Reminder with { To = "555-0142" }, default)).Value.Id);
    }

    [Fact]
    public async Task A_marketing_email_with_no_marketing_sender_is_a_recorded_failure()
    {
        var refused = (await _sender.Email("billing-app", "k1", Invoice with { Purpose = Purpose.Marketing }, default)).Value;
        Assert.Equal((Status.Failed, Failure.SenderNotConfigured), (refused.Status, refused.Failure!.Code));
        Assert.Empty(_provider.Asked);
    }

    [Fact]
    public async Task What_the_provider_refuses_is_failed_for_good_under_that_key()
    {
        _provider.Answer = _ => new(ProviderOutcome.Refused, null, "ringcentral 400: bad number +19125550142");
        var refused = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;
        _provider.Answer = _ => new(ProviderOutcome.Accepted, "p-2");
        var again = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;

        Assert.Equal((Status.Failed, Failure.ProviderRefused), (refused.Status, refused.Failure!.Code));
        Assert.Equal(Status.Failed, again.Status);
        Assert.Single(_provider.Asked);
    }

    [Fact]
    public async Task What_the_provider_did_not_take_is_sent_on_the_repeat()
    {
        _provider.Answer = _ => new(ProviderOutcome.NotTaken, null, "ringcentral 429");
        var first = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;
        _provider.Answer = _ => new(ProviderOutcome.Accepted, "p-2");
        _clock.Now = Noon.AddMinutes(1);
        var again = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;

        Assert.Equal((Status.Failed, Failure.ProviderNotTaken), (first.Status, first.Failure!.Code));
        Assert.Equal((Status.Sent, "p-2", first.Id), (again.Status, again.ProviderId, again.Id));
        Assert.Null(again.Failure);
        Assert.Equal(2, _provider.Asked.Count);
        Assert.Single(_ledger.Held);
    }

    [Fact]
    public async Task A_text_that_got_no_answer_is_unconfirmed_and_never_sent_again()
    {
        _provider.Answer = _ => throw new HttpRequestException("connection reset");
        var first = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;
        _provider.Answer = _ => new(ProviderOutcome.Accepted, "p-2");
        var again = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;

        Assert.Equal(Status.Unconfirmed, first.Status);
        Assert.Equal(Status.Unconfirmed, again.Status);
        Assert.Single(_provider.Asked);
    }

    [Fact]
    public async Task An_email_that_got_no_answer_is_asked_again_under_the_same_provider_key()
    {
        _provider.Answer = _ => new(ProviderOutcome.Unanswered, null, "resend 502");
        var first = (await _sender.Email("billing-app", "k1", Invoice, default)).Value;
        _provider.Answer = _ => new(ProviderOutcome.Accepted, "re-1");
        _clock.Now = Noon.AddMinutes(1);
        var again = (await _sender.Email("billing-app", "k1", Invoice, default)).Value;

        Assert.Equal(Status.Unconfirmed, first.Status);
        Assert.Equal((Status.Sent, first.Id), (again.Status, again.Id));
        Assert.Equal(2, _provider.Keys.Count);
        Assert.Single(_provider.Keys.Distinct());
    }

    [Fact]
    public async Task A_repeat_while_the_first_is_in_flight_is_told_so()
    {
        Result? during = null;
        _provider.Answer = _ =>
        {
            during = _sender.Text("billing-app", "k1", Reminder, default).GetAwaiter().GetResult();
            return new(ProviderOutcome.Accepted, "p-1");
        };
        await _sender.Text("billing-app", "k1", Reminder, default);

        Assert.Equal("in_progress", during!.Error.Code);
        Assert.Single(_provider.Asked);
    }

    [Fact]
    public async Task A_text_whose_process_died_mid_send_becomes_unconfirmed_on_the_repeat()
    {
        _ledger.Held.Add(Outbound.Text(Guid.CreateVersion7(), new Origin("billing-app", "k1", Sender.Hash("text", Reminder), "billing-app", null),
            Purpose.Transactional, Book.Senders, Reminder.To, Reminder.Body!, [], Noon));
        _clock.Now = Noon.AddMinutes(10);

        var again = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;

        Assert.Equal((Status.Unconfirmed, Failure.ProviderUnanswered), (again.Status, again.Failure!.Code));
        Assert.Empty(_provider.Asked);
        Assert.Equal(Status.Unconfirmed, _ledger.Held.Single().Status);
    }

    [Fact]
    public async Task An_email_goes_as_the_transactional_sender_with_the_team_copied_blind()
    {
        var sent = (await _sender.Email("billing-app", "k1", Invoice with { Cc = ["Sam@Example.com"] }, default)).Value;
        var content = (EmailContent)sent.Content;

        Assert.Equal(("billing@example.com", "pat@example.com", Status.Sent), (sent.From, sent.To, sent.Status));
        Assert.Equal(["sam@example.com"], content.Cc);
        Assert.Equal(["billing@example.com"], content.Bcc);
    }

    [Fact]
    public async Task Reads_ask_by_one_contact_point_or_a_reference_normalized()
    {
        var reads = new CommunicationReads(_ledger);
        SearchAsk ask = new(null, null, null, null, null, null, null, null, null);

        Assert.Equal("invalid_request", (await reads.Search(ask, default)).Error.Code);
        Assert.Equal("invalid_request", (await reads.Search(ask with { Phone = "9125550142", Email = "p@example.com" }, default)).Error.Code);
        Assert.Equal("invalid_phone_number", (await reads.Search(ask with { Phone = "123" }, default)).Error.Code);
        Assert.Equal("invalid_reference", (await reads.Search(ask with { Reference = "invoice" }, default)).Error.Code);

        await reads.Search(ask with { Phone = "(912) 555-0142", Limit = 5000 }, default);
        Assert.Equal(("+19125550142", CommunicationReads.MaxPage), (_ledger.Asked!.ContactPoint, _ledger.Asked.Limit));
        await reads.Search(ask with { Email = " Pat@Example.com", Reference = "work_order:WO:7" }, default);
        Assert.Equal(("pat@example.com", "work_order", "WO:7", 50),
            (_ledger.Asked!.ContactPoint, _ledger.Asked.Reference!.Kind, _ledger.Asked.Reference.Id, _ledger.Asked.Limit));

        Assert.Equal("not_found", (await reads.One(Guid.NewGuid(), default)).Error.Code);
    }

    [Fact]
    public async Task A_send_to_a_suppressed_recipient_is_refused_recorded_and_no_provider_is_asked()
    {
        _suppressions.Held.Add(new("+19125550142", Domain.Suppressions.Scope.All, Domain.Suppressions.Causes.StopReply, Noon));

        var refused = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;
        var again = (await _sender.Text("billing-app", "k1", Reminder, default)).Value;

        Assert.Equal((Status.Failed, Failure.Suppressed), (refused.Status, refused.Failure!.Code));
        Assert.Equal(refused, again);
        Assert.Empty(_provider.Asked);
        Assert.Equal(refused, Assert.Single(_ledger.Held));
    }

    [Fact]
    public async Task A_marketing_unsubscribe_stops_marketing_and_never_a_transactional_send()
    {
        _suppressions.Held.Add(new("pat@example.com", Domain.Suppressions.Scope.Marketing, Domain.Suppressions.Causes.Unsubscribe, Noon));

        // Senders that include a marketing one.
        var sender = new Sender(_ledger, _suppressions, _provider, _provider, _provider, Book.Plain, _clock, NullLogger<Sender>.Instance);
        var invoice = (await sender.Email("billing-app", "k1", Invoice, default)).Value;
        var news = (await sender.Email("billing-app", "k2", Invoice with { Purpose = Purpose.Marketing }, default)).Value;

        Assert.Equal(Status.Sent, invoice.Status);
        Assert.Equal((Status.Failed, Failure.Suppressed), (news.Status, news.Failure!.Code));
        Assert.Single(_provider.Asked);
    }

    [Fact]
    public async Task A_call_is_placed_by_ringing_the_staff_phone_and_showing_our_line()
    {
        var placed = (await _sender.Call("billing-app", "c1", new PlaceCall("912-555-0142", Purpose.Transactional, Reason: "callback"), default)).Value;
        var again = (await _sender.Call("billing-app", "c1", new PlaceCall("912-555-0142", Purpose.Transactional, Reason: "callback"), default)).Value;

        Assert.Equal((Channel.Call, Direction.Outbound, Status.Sent, "+19125550100", "+19125550142"),
            (placed.Channel, placed.Direction, placed.Status, placed.From, placed.To));
        Assert.Equal(new CallContent(0, null, null, "+19125550111"), placed.Content);
        Assert.Equal(placed, again);
        Assert.Single(_provider.Asked);     // the repeat rings nobody
    }

    [Fact]
    public async Task The_caller_may_name_the_phone_to_ring_and_one_that_is_not_a_number_is_refused()
    {
        var named = (await _sender.Call("billing-app", "c1", new PlaceCall("9125550142", Purpose.Transactional, Ring: "(912) 555-0199"), default)).Value;
        var bad = (await _sender.Call("billing-app", "c2", new PlaceCall("9125550142", Purpose.Transactional, Ring: "front desk"), default)).Value;

        Assert.Equal("+19125550199", ((CallContent)named.Content).Ring);
        Assert.Equal((Status.Failed, Failure.InvalidPhone), (bad.Status, bad.Failure!.Code));
        Assert.Single(_provider.Asked);
    }

    [Fact]
    public async Task A_call_that_may_have_rung_is_never_placed_again_under_its_key()
    {
        _provider.Answer = _ => new ProviderAnswer(ProviderOutcome.Unanswered, null, "timeout");
        var first = (await _sender.Call("billing-app", "c1", new PlaceCall("9125550142", Purpose.Transactional), default)).Value;
        _provider.Answer = _ => new ProviderAnswer(ProviderOutcome.Accepted, "ringout:1");
        var again = (await _sender.Call("billing-app", "c1", new PlaceCall("9125550142", Purpose.Transactional), default)).Value;

        Assert.Equal((Status.Unconfirmed, Status.Unconfirmed), (first.Status, again.Status));
        Assert.Single(_provider.Asked);
    }

    [Fact]
    public async Task A_call_to_a_suppressed_number_is_refused_and_a_call_needs_a_purpose()
    {
        _suppressions.Held.Add(new("+19125550142", Domain.Suppressions.Scope.All, Domain.Suppressions.Causes.StopReply, Noon));

        var refused = (await _sender.Call("billing-app", "c1", new PlaceCall("9125550142", Purpose.Transactional), default)).Value;
        var noPurpose = await _sender.Call("billing-app", "c2", new PlaceCall("9125550143", null), default);

        Assert.Equal(Failure.Suppressed, refused.Failure!.Code);
        Assert.True(noPurpose.IsFailure);
        Assert.Empty(_provider.Asked);
    }
}
