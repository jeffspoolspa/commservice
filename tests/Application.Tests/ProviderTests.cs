using System.Text.Json;
using Domain.Communications;
using Domain.Contacts;
using Providers;

namespace Application.Tests;

/// <summary>The adapters against a scripted HTTP stack: what they send, and what they make of the answer.</summary>
public class ProviderTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Origin Origin = new("billing-app", "k1", "h", "billing-app", null);

    private static Communication Email() => Outbound.Email(Guid.CreateVersion7(), Origin, Purpose.Transactional, Book.Senders,
        "pat@example.com", "Your invoice", "<p>Hi</p>", null, [EmailAddress.Parse("sam@example.com").Value], [], Noon);

    private static Communication Text() => Outbound.Text(Guid.CreateVersion7(), Origin, Purpose.Transactional, Book.Senders,
        "9125550142", "See you Tuesday.", [], Noon);

    private static ProviderOptions Configured() => new()
    {
        Resend = { ApiKey = "re_test", BaseUrl = "https://resend.test" },
        RingCentral = { ClientId = "id", ClientSecret = "secret", Jwt = "jwt", Server = "https://rc.test" },
    };

    private static RingCentralTextCarrier Carrier(Wire wire, ProviderOptions options)
    {
        var monitor = new Monitor<ProviderOptions>(options);
        return new RingCentralTextCarrier(wire, monitor, new RingCentralSession(wire, monitor, new Clock(Noon)));
    }

    [Fact]
    public async Task Resend_is_sent_the_email_under_our_key_and_its_id_is_the_provider_id()
    {
        var wire = new Wire((_, _) => Wire.Json(200, """{"id":"re-123"}"""));
        var answer = await new ResendEmailSender(wire, new Monitor<ProviderOptions>(Configured())).Send(Email(), "pk-1", default);

        Assert.Equal((ProviderOutcome.Accepted, "re-123"), (answer.Outcome, answer.ProviderId));
        var (request, body) = Assert.Single(wire.Sent);
        Assert.Equal("https://resend.test/emails", request.RequestUri!.ToString());
        Assert.Equal("Bearer re_test", request.Headers.Authorization!.ToString());
        Assert.Equal("pk-1", Assert.Single(request.Headers.GetValues("Idempotency-Key")));
        var sent = JsonDocument.Parse(body).RootElement;
        Assert.Equal("The Family <billing@example.com>", sent.GetProperty("from").GetString());
        Assert.Equal("pat@example.com", sent.GetProperty("to")[0].GetString());
        Assert.Equal("sam@example.com", sent.GetProperty("cc")[0].GetString());
        Assert.Equal("billing@example.com", sent.GetProperty("bcc")[0].GetString());
        Assert.Equal("billing@example.com", sent.GetProperty("reply_to").GetString());
        Assert.False(sent.TryGetProperty("text", out _));     // no text part given, none sent
        Assert.False(sent.TryGetProperty("headers", out _));  // it answers nothing
    }

    [Fact]
    public async Task An_answer_tells_mail_programs_which_email_it_answers()
    {
        var wire = new Wire((_, _) => Wire.Json(200, """{"id":"re-123"}"""));
        var email = Email();
        email = email with { Content = (EmailContent)email.Content with { Thread = new(null, ["<a@x>", "<b@x>"]) } };
        await new ResendEmailSender(wire, new Monitor<ProviderOptions>(Configured())).Send(email, "pk-1", default);

        var headers = JsonDocument.Parse(Assert.Single(wire.Sent).Body).RootElement.GetProperty("headers");
        Assert.Equal(("<b@x>", "<a@x> <b@x>"), (headers.GetProperty("In-Reply-To").GetString(), headers.GetProperty("References").GetString()));
    }

    [Theory]
    [InlineData(422, ProviderOutcome.Refused)]
    [InlineData(429, ProviderOutcome.NotTaken)]
    [InlineData(500, ProviderOutcome.Unanswered)]
    public async Task Resends_refusals_are_read_by_the_domains_rule(int status, ProviderOutcome outcome)
    {
        var wire = new Wire((_, _) => Wire.Json(status, """{"message":"no"}"""));
        var answer = await new ResendEmailSender(wire, new Monitor<ProviderOptions>(Configured())).Send(Email(), "pk-1", default);
        Assert.Equal(outcome, answer.Outcome);
    }

    [Fact]
    public async Task With_no_key_configured_nothing_is_asked_of_resend()
    {
        var wire = new Wire((_, _) => Wire.Json(200, "{}"));
        var answer = await new ResendEmailSender(wire, new Monitor<ProviderOptions>(new())).Send(Email(), "pk-1", default);
        Assert.Equal(ProviderOutcome.NotTaken, answer.Outcome);
        Assert.Empty(wire.Sent);
    }

    [Fact]
    public async Task RingCentral_buys_one_token_and_texts_from_the_line()
    {
        var wire = new Wire((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/oauth/token")
            ? Wire.Json(200, """{"access_token":"tok","expires_in":3600}""")
            : Wire.Json(200, """{"id":987654}"""));
        var carrier = Carrier(wire, Configured());

        var answer = await carrier.Send(Text(), default);
        await carrier.Send(Text(), default);

        Assert.Equal((ProviderOutcome.Accepted, "987654"), (answer.Outcome, answer.ProviderId));
        Assert.Equal(3, wire.Sent.Count);       // one token, two texts
        Assert.Equal("Basic aWQ6c2VjcmV0", wire.Sent[0].Request.Headers.Authorization!.ToString());
        Assert.Contains("assertion=jwt", wire.Sent[0].Body);
        var (request, body) = wire.Sent[1];
        Assert.Equal("https://rc.test/restapi/v1.0/account/~/extension/~/sms", request.RequestUri!.ToString());
        Assert.Equal("Bearer tok", request.Headers.Authorization!.ToString());
        var sent = JsonDocument.Parse(body).RootElement;
        Assert.Equal("+19125550100", sent.GetProperty("from").GetProperty("phoneNumber").GetString());
        Assert.Equal("+19125550142", sent.GetProperty("to")[0].GetProperty("phoneNumber").GetString());
        Assert.Equal("See you Tuesday.", sent.GetProperty("text").GetString());
    }

    [Fact]
    public async Task RingCentral_is_asked_to_ring_the_staff_phone_then_the_customer_showing_our_line()
    {
        var wire = new Wire((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/oauth/token")
            ? Wire.Json(200, """{"access_token":"tok","expires_in":3600}""")
            : Wire.Json(200, """{"id":"Y3MxNzE4","status":{"callStatus":"InProgress"}}"""));
        var monitor = new Monitor<ProviderOptions>(Configured());
        var call = Outbound.Call(Guid.CreateVersion7(), Origin, Purpose.Transactional, Book.Senders, "9125550142", null, [], Noon);

        var answer = await new RingCentralCallCarrier(wire, monitor, new RingCentralSession(wire, monitor, new Clock(Noon))).Place(call, default);

        Assert.Equal((ProviderOutcome.Accepted, "ringout:Y3MxNzE4"), (answer.Outcome, answer.ProviderId));
        var (request, body) = wire.Sent[1];
        Assert.Equal("https://rc.test/restapi/v1.0/account/~/extension/~/ring-out", request.RequestUri!.ToString());
        var sent = JsonDocument.Parse(body).RootElement;
        Assert.Equal(("+19125550111", "+19125550142", "+19125550100", true),
            (sent.GetProperty("from").GetProperty("phoneNumber").GetString(), sent.GetProperty("to").GetProperty("phoneNumber").GetString(),
             sent.GetProperty("callerId").GetProperty("phoneNumber").GetString(), sent.GetProperty("playPrompt").GetBoolean()));
    }

    [Fact]
    public async Task A_token_ringcentral_will_not_give_means_nothing_was_sent()
    {
        var wire = new Wire((_, _) => Wire.Json(400, """{"error":"invalid_grant"}"""));
        var answer = await Carrier(wire, Configured()).Send(Text(), default);
        Assert.Equal(ProviderOutcome.NotTaken, answer.Outcome);
        Assert.Single(wire.Sent);
    }

    [Fact]
    public async Task With_ringcentral_not_configured_nothing_is_asked()
    {
        var wire = new Wire((_, _) => Wire.Json(200, "{}"));
        var answer = await Carrier(wire, new()).Send(Text(), default);
        Assert.Equal(ProviderOutcome.NotTaken, answer.Outcome);
        Assert.Empty(wire.Sent);
    }

    [Fact]
    public async Task With_an_outbox_nothing_is_sent_and_the_message_is_a_file()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"outbox-{Guid.NewGuid():N}");
        try
        {
            var wire = new Wire((_, _) => Wire.Json(500, "{}"));
            var options = Configured();
            options.Outbox = folder;
            var (email, text) = (Email(), Text());

            var emailed = await new ResendEmailSender(wire, new Monitor<ProviderOptions>(options)).Send(email, "pk-1", default);
            var texted = await Carrier(wire, options).Send(text, default);

            Assert.Empty(wire.Sent);
            Assert.Equal((ProviderOutcome.Accepted, $"outbox:{email.Id}.html"), (emailed.Outcome, emailed.ProviderId));
            Assert.Equal((ProviderOutcome.Accepted, $"outbox:{text.Id}.txt"), (texted.Outcome, texted.ProviderId));
            Assert.Contains("<p>Hi</p>", await File.ReadAllTextAsync(Path.Combine(folder, $"{email.Id}.html")));
            Assert.Contains("See you Tuesday.", await File.ReadAllTextAsync(Path.Combine(folder, $"{text.Id}.txt")));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }
}
