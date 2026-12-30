using System.Security.Cryptography;
using System.Text;
using Application.Callbacks;
using Application.Ingesting;
using Application.Reads;
using Application.Sending;
using Domain.Communications;
using Domain.Sources;
using Microsoft.Extensions.Logging.Abstractions;
using Providers;

namespace Application.Tests;

/// <summary>Emails that answer one another share a thread, whichever of them is seen first and whoever sent them.</summary>
public class ThreadTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly MemoryLedger _ledger = new();
    private readonly MemorySources _sources = new();
    private readonly MemorySuppressions _suppressions = new();
    private readonly Clock _clock = new(Noon.AddMinutes(-5));   // we write first, they answer at noon
    private readonly Provider _provider = new();
    private readonly History _history = new();

    private Sender Sender => new(_ledger, _suppressions, _provider, _provider, _provider, Book.Plain, _clock, NullLogger<Sender>.Instance);
    private EmailReports Reports => new(_ledger, _suppressions, NullLogger<EmailReports>.Instance);
    private Ingestion Ingestion => new(_ledger, _sources, _suppressions, _history, _history, [_history], Book.Plain, _clock, NullLogger<Ingestion>.Instance);

    private async Task<Communication> Send(string key, Guid? inReplyTo = null)
    {
        _provider.Answer = _ => new(ProviderOutcome.Accepted, key);
        return (await Sender.Email("app", key, new SendEmail("pat@example.com", "Items reported", "<p>Hi</p>", Purpose.Transactional, InReplyTo: inReplyTo), default)).Value;
    }

    private Task Accepted(string key, string messageId) =>
        Reports.Take(new EmailSeen(key, EmailEvent.Delivered, Noon, MessageId: messageId), default);

    private async Task<Communication> Arrives(string id, string messageId, params string[] answers)
    {
        _sources.Held[Source.Mailbox] = Source.New(Source.Mailbox).Read(new Window(Noon.AddDays(-1), Noon.AddMinutes(-10)), Noon.AddMinutes(-10));
        _history.Mail = _ => [new MailSeen(id, false, "pat@example.com", null, ["billing@example.com"], [], "Re: Items reported", null, "Yes", Noon, new(messageId, answers))];
        await Ingestion.Mail(default);
        return Held(_ledger.Held.Single(c => c.ProviderId == id).Id);
    }

    private Communication Held(Guid id) => _ledger.Held.Single(c => c.Id == id);

    [Fact]
    public async Task An_email_starts_a_thread_of_its_own_and_a_text_has_none()
    {
        var first = await Send("k1");
        var second = await Send("k2");
        var text = (await Sender.Text("app", "k3", new SendText("912-555-0142", "Hi", Purpose.Transactional), default)).Value;

        Assert.Equal((first.Id, second.Id, (Guid?)null), (first.ThreadId!.Value, second.ThreadId!.Value, text.ThreadId));
    }

    [Fact]
    public async Task A_customers_reply_joins_the_very_email_it_answers()
    {
        var one = await Send("k1");
        var two = await Send("k2");
        await Accepted("k1", "<one@x>");
        await Accepted("k2", "<two@x>");

        var reply = await Arrives("g-1", "<reply@x>", "<two@x>");

        Assert.Equal(two.ThreadId, reply.ThreadId);
        Assert.Equal(one.Id, Held(one.Id).ThreadId);
    }

    [Fact]
    public async Task A_reply_seen_before_we_learn_our_emails_id_joins_it_when_we_do()
    {
        var sent = await Send("k1");
        var reply = await Arrives("g-1", "<reply@x>", "<one@x>");
        Assert.NotEqual(sent.ThreadId, reply.ThreadId);

        await Accepted("k1", "<one@x>");

        Assert.Equal(Held(sent.Id).ThreadId, Held(reply.Id).ThreadId);
    }

    [Fact]
    public async Task Our_answer_is_in_the_thread_and_names_our_own_email_and_the_next_reply_joins_too()
    {
        var sent = await Send("k1");
        await Accepted("k1", "<one@x>");

        var answer = await Send("k2", sent.Id);
        var reply = await Arrives("g-1", "<reply@x>", "<one@x>", "<never-reported@x>");

        Assert.Equal(["<one@x>"], ((EmailContent)_provider.Asked[^1].Content).Thread!.Answers);
        Assert.Equal((sent.ThreadId, sent.ThreadId), (answer.ThreadId, reply.ThreadId));
    }

    [Fact]
    public async Task Our_answer_is_in_the_thread_even_when_the_email_it_answers_has_no_id_yet()
    {
        var sent = await Send("k1");
        Assert.Equal(sent.ThreadId, (await Send("k2", sent.Id)).ThreadId);
    }

    [Fact]
    public async Task An_emails_id_is_learnt_once_and_a_report_that_changes_nothing_else_still_teaches_it()
    {
        await Send("k1");
        await Reports.Take(new EmailSeen("k1", EmailEvent.Sent, Noon, MessageId: "<one@x>"), default);
        await Reports.Take(new EmailSeen("k1", EmailEvent.Delivered, Noon, MessageId: "<other@x>"), default);

        var held = Assert.Single(_ledger.Held);
        Assert.Equal((Status.Delivered, "<one@x>"), (held.Status, ((EmailContent)held.Content).Thread!.MessageId));
    }

    [Theory]
    [InlineData("\"message_id\":\"<one@x>\",", "<one@x>")]
    [InlineData("\"message_id\":\"no brackets\",", null)]
    [InlineData("", null)]
    public void The_providers_report_carries_the_emails_id(string field, string? expected)
    {
        const string secret = "whsec_dGVzdC1zZWNyZXQtdGVzdC1zZWNyZXQ=";
        var body = $$"""{"type":"email.sent","created_at":"2026-12-10T11:59:00.000Z","data":{ {{field}} "email_id":"k1"} }""";
        var at = Noon.ToUnixTimeSeconds();
        var signature = "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret[6..]), Encoding.UTF8.GetBytes($"m.{at}.{body}")));
        var callbacks = new ResendCallbacks(new Monitor<ProviderOptions>(new() { Resend = { WebhookSecret = secret } }), _clock);

        Assert.Equal(expected, callbacks.Read(body, "m", at.ToString(), signature).Seen!.MessageId);
    }

    [Fact]
    public async Task A_thread_alone_is_enough_to_search_by()
    {
        var thread = Guid.NewGuid();
        Assert.True((await new CommunicationReads(_ledger).Search(new SearchAsk(null, null, null, null, null, null, null, null, null, thread), default)).IsSuccess);
        Assert.Equal(thread, _ledger.Asked!.Thread);
    }
}
