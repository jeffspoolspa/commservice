using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.Callbacks;
using Application.Suppressing;
using Domain.Communications;
using Domain.Senders;
using Domain.Suppressions;
using Microsoft.Extensions.Logging.Abstractions;
using Providers;

namespace Application.Tests;

/// <summary>What Resend tells us after taking an email: checked as Resend's, read, and applied.</summary>
public class EmailReportTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "whsec_dGVzdC1zZWNyZXQtdGVzdC1zZWNyZXQ=";
    private readonly MemoryLedger _ledger = new();
    private readonly MemorySuppressions _suppressions = new();
    private EmailReports Reports => new(_ledger, _suppressions, NullLogger<EmailReports>.Instance);

    private Communication Sent(SenderBook senders, string providerId = "re-1")
    {
        var email = Outbound.Email(Guid.NewGuid(), new Origin("billing-app", providerId, "h", "pat", null), Purpose.Transactional, senders,
            "pat@example.com", "Your invoice", "<p>Hi</p>", null, [], [], Noon).Settled(new ProviderAnswer(ProviderOutcome.Accepted, providerId), Noon);
        _ledger.Held.Add(email);
        return email;
    }

    private static string Sign(string id, long timestamp, string body) => "v1," + Convert.ToBase64String(
        HMACSHA256.HashData(Convert.FromBase64String(Secret[6..]), Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}")));

    private static ResendCallbacks Callbacks(string? secret = Secret) =>
        new(new Monitor<ProviderOptions>(new() { Resend = { WebhookSecret = secret } }), new Clock(Noon));

    private const string Bounce = """
        {"type":"email.bounced","created_at":"2026-12-10T11:59:00.000Z","data":{"email_id":"re-1","to":["pat@example.com"],
         "bounce":{"message":"The recipient's email address does not exist.","subType":"General","type":"Permanent"}}}
        """;

    [Fact]
    public async Task A_delivery_report_marks_the_email_delivered()
    {
        var email = Sent(Book.Plain);

        Assert.Equal(ReportOutcome.Changed, await Reports.Take(new EmailSeen("re-1", EmailEvent.Delivered, Noon.AddMinutes(1)), default));
        Assert.Equal(ReportOutcome.Unchanged, await Reports.Take(new EmailSeen("re-1", EmailEvent.Delivered, Noon.AddMinutes(2)), default));

        var held = Assert.Single(_ledger.Held);
        Assert.Equal((email.Id, Status.Delivered, Noon.AddMinutes(1)), (held.Id, held.Status, held.DeliveredAt!.Value));
        Assert.Empty(_suppressions.Held);
    }

    [Fact]
    public async Task A_hard_bounce_fails_the_email_and_suppresses_its_recipient()
    {
        var email = Sent(Book.Plain);

        await Reports.Take(new EmailSeen("re-1", EmailEvent.Bounced, Noon.AddMinutes(1), Permanent: true, "Permanent: General"), default);

        Assert.Equal((Status.Failed, Failure.NotDelivered), (_ledger.Held[0].Status, _ledger.Held[0].Failure!.Code));
        Assert.Equal(new Suppression("pat@example.com", Scope.All, Causes.Bounce, Noon.AddMinutes(1), email.Id), Assert.Single(_suppressions.Held));
    }

    [Fact]
    public async Task A_complaint_suppresses_the_recipient_and_the_email_stays_delivered()
    {
        Sent(Book.Plain);
        await Reports.Take(new EmailSeen("re-1", EmailEvent.Delivered, Noon.AddMinutes(1)), default);

        Assert.Equal(ReportOutcome.Changed, await Reports.Take(new EmailSeen("re-1", EmailEvent.Complained, Noon.AddMinutes(9)), default));

        Assert.Equal(Status.Delivered, _ledger.Held[0].Status);
        Assert.Equal(Causes.Complaint, Assert.Single(_suppressions.Held).Cause);
    }

    [Fact]
    public async Task A_bounce_on_an_email_with_a_blind_copy_suppresses_nobody()
    {
        Sent(Book.Senders);     // the team's blind copy is on it: the report does not say who bounced

        Assert.Equal(ReportOutcome.Unchanged, await Reports.Take(new EmailSeen("re-1", EmailEvent.Bounced, Noon, Permanent: true), default));

        Assert.Equal(Status.Sent, _ledger.Held[0].Status);
        Assert.Empty(_suppressions.Held);
    }

    [Fact]
    public async Task A_report_about_an_email_we_did_not_send_is_passed_over() =>
        Assert.Equal(ReportOutcome.Unknown, await Reports.Take(new EmailSeen("re-other", EmailEvent.Delivered, Noon), default));

    [Fact]
    public void A_call_signed_by_resend_is_read_as_a_report()
    {
        var call = Callbacks().Read(Bounce, "msg_1", "1796904000", Sign("msg_1", 1796904000, Bounce));

        Assert.Equal(CallbackKind.Report, call.Kind);
        Assert.Equal(new EmailSeen("re-1", EmailEvent.Bounced, Noon.AddMinutes(-1), true,
            "Permanent: General: The recipient's email address does not exist."), call.Seen);
    }

    [Fact]
    public void One_good_signature_among_several_is_enough() =>
        Assert.Equal(CallbackKind.Report, Callbacks().Read(Bounce, "msg_1", "1796904000", $"v1,AAAA v2,zzz {Sign("msg_1", 1796904000, Bounce)}").Kind);

    [Theory]
    [InlineData("msg_1", "1796904000", null)]                       // no signature
    [InlineData("msg_1", "1796904000", "v1,AAAA")]                  // not ours
    [InlineData("msg_2", "1796904000", "sign:msg_1")]               // signed for another call
    [InlineData("msg_1", "1796902400", "sign:msg_1:1796902400")]    // truly signed, and too old: a replay
    [InlineData("msg_1", "soon", "v1,AAAA")]
    public void A_call_that_is_not_resends_is_refused(string id, string timestamp, string? signature)
    {
        if (signature is not null && signature.StartsWith("sign:"))
        {
            var parts = signature.Split(':');
            signature = Sign(parts[1], parts.Length > 2 ? long.Parse(parts[2]) : 1796904000, Bounce);
        }
        Assert.Equal(CallbackKind.NotAuthentic, Callbacks().Read(Bounce, id, timestamp, signature).Kind);
    }

    [Fact]
    public void A_changed_body_is_refused() =>
        Assert.Equal(CallbackKind.NotAuthentic, Callbacks().Read(Bounce.Replace("re-1", "re-2"), "msg_1", "1796904000", Sign("msg_1", 1796904000, Bounce)).Kind);

    [Fact]
    public void With_no_secret_every_call_is_refused() =>
        Assert.Equal(CallbackKind.NotConfigured, Callbacks(null).Read(Bounce, "msg_1", "1796904000", Sign("msg_1", 1796904000, Bounce)).Kind);

    [Theory]
    [InlineData("email.sent", EmailEvent.Sent)]
    [InlineData("email.delivered", EmailEvent.Delivered)]
    [InlineData("email.delivery_delayed", EmailEvent.Delayed)]
    [InlineData("email.complained", EmailEvent.Complained)]
    [InlineData("email.failed", EmailEvent.Failed)]
    [InlineData("email.suppressed", EmailEvent.Suppressed)]
    public void Each_email_event_we_track_is_read(string type, EmailEvent what)
    {
        var seen = ResendCallbacks.Report(JsonDocument.Parse(
            $$"""{"type":"{{type}}","created_at":"2026-12-10T12:00:00Z","data":{"email_id":"re-9","failed":{"reason":"reached_daily_quota"} } }""").RootElement)!;
        Assert.Equal(("re-9", what, Noon, false), (seen.ProviderId, seen.Event, seen.At, seen.Permanent));
    }

    [Theory]
    [InlineData("""{"type":"email.opened","created_at":"2026-12-10T12:00:00Z","data":{"email_id":"re-9"}}""")]
    [InlineData("""{"type":"contact.created","created_at":"2026-12-10T12:00:00Z","data":{"id":"c"}}""")]
    [InlineData("""{"type":"email.delivered","created_at":"2026-12-10T12:00:00Z","data":{}}""")]
    [InlineData("""{"type":"email.delivered","data":{"email_id":"re-9"}}""")]
    [InlineData("""[]""")]
    public void Anything_else_is_passed_over(string body) =>
        Assert.Null(ResendCallbacks.Report(JsonDocument.Parse(body).RootElement));

    [Fact]
    public async Task A_caller_sets_sees_and_lifts_a_suppression()
    {
        var book = new SuppressionBook(_suppressions, new Clock(Noon));

        var made = (await book.Add(new Suppress(null, "Pat@Example.com", Scope.Marketing, "unsubscribe", "footer link"), default)).Value;
        var again = (await book.Add(new Suppress(null, "pat@example.com", Scope.Marketing), default)).Value;

        Assert.Equal(new Suppression("pat@example.com", Scope.Marketing, Causes.Unsubscribe, Noon, null, "footer link"), made);
        Assert.Equal(made, again);      // already in force: the one that stands
        Assert.Equal([made], (await book.For(null, "PAT@example.com", default)).Value);
        Assert.Equal(1, (await book.Lift(null, "pat@example.com", default)).Value);
        Assert.Empty((await book.For(null, "pat@example.com", default)).Value);
    }

    [Theory]
    [InlineData(null, null, Scope.All, null)]                       // nobody named
    [InlineData("9125550142", "pat@example.com", Scope.All, null)]  // two named
    [InlineData("12", null, Scope.All, null)]                       // not a number
    [InlineData("9125550142", null, null, null)]                    // no scope
    [InlineData("9125550142", null, Scope.All, "bounce")]           // a cause only the provider gives
    public async Task A_suppression_that_names_nobody_or_nothing_is_refused(string? phone, string? email, Scope? scope, string? cause)
    {
        Assert.True((await new SuppressionBook(_suppressions, new Clock(Noon)).Add(new Suppress(phone, email, scope, cause), default)).IsFailure);
        Assert.Empty(_suppressions.Held);
    }
}
