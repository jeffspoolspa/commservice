using Domain.Communications;
using Domain.Sources;
using Providers;

namespace Application.Tests;

public class ResendInboxTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Window Day = new(Noon.AddDays(-1), Noon);

    private static ResendInbox Inbox(Wire wire, string? key = "re_test", string? inbox = "Quotes@Example.com") =>
        new(wire, new Monitor<ProviderOptions>(new() { Resend = { ApiKey = key, BaseUrl = "https://resend.test", Inbox = inbox } }));

    private static async Task<List<MailSeen>> All(IAsyncEnumerable<MailSeen> items)
    {
        var all = new List<MailSeen>();
        await foreach (var item in items) all.Add(item);
        return all;
    }

    [Fact]
    public async Task The_messages_of_the_window_are_read_thread_by_thread_in_and_out()
    {
        var wire = new Wire((request, _) => request.RequestUri!.PathAndQuery switch
        {
            "/inboxes/quotes%40example.com/threads?limit=100" => Wire.Json(200, """
                {"object":"list","has_more":false,"data":[
                  {"id":"t-1","received_at":"2026-12-10T10:00:00Z"},
                  {"id":"t-old","received_at":"2026-11-01T10:00:00Z"}]}
                """),
            "/inboxes/quotes%40example.com/threads/t-1/emails?limit=100" => Wire.Json(200, """
                {"object":"list","has_more":false,"data":[
                  {"id":"e-0","direction":"inbound","from":"pat@example.com","to":["quotes@example.com"],"subject":"Old","text":"x","received_at":"2026-12-01T09:00:00Z"},
                  {"id":"e-1","message_id":"<e1@mail.example.com>","direction":"inbound","from":"Pat Doe <Pat@Example.com>","to":["quotes@example.com"],"cc":["sam@example.com"],"subject":"A quote?","html":"<p>Hi</p>","text":"Hi","received_at":"2026-12-10T09:00:00Z"},
                  {"id":"e-2","direction":"outbound","from":"quotes@example.com","to":["pat@example.com"],"subject":"Re: A quote?","text":"Sure","received_at":"2026-12-10T10:00:00Z"}]}
                """),
            var other => throw new InvalidOperationException(other),
        });

        var seen = await All(Inbox(wire).Read(Day, default));

        Assert.Equal(["e-1", "e-2"], seen.Select(m => m.ProviderId));
        Assert.Equal((false, "Pat@Example.com", "Pat Doe", "A quote?", "<p>Hi</p>", "Hi", Noon.AddHours(-3)),
            (seen[0].InSent, seen[0].From, seen[0].FromName, seen[0].Subject, seen[0].Html, seen[0].Text, seen[0].At));
        Assert.Equal(["quotes@example.com"], seen[0].To);
        Assert.Equal(["sam@example.com"], seen[0].Cc);
        Assert.Equal("<e1@mail.example.com>", seen[0].Thread!.MessageId);
        Assert.Null(seen[1].Thread);
        Assert.True(seen[1].InSent);
        Assert.All(wire.Sent, sent => Assert.Equal("Bearer re_test", sent.Request.Headers.Authorization!.ToString()));
        // The old thread's messages were never asked for.
        Assert.Equal(2, wire.Sent.Count);
    }

    [Fact]
    public async Task A_refusal_names_the_provider_and_its_one_word_reason_and_none_of_its_sentence()
    {
        var wire = new Wire((_, _) => Wire.Json(401, """{"statusCode":401,"name":"restricted_api_key","message":"This API key is restricted to only send emails"}"""));
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => All(Inbox(wire).Read(Day, default)));
        Assert.Equal("resend 401 restricted_api_key reading the inbox's threads", failed.Message);
    }

    [Fact]
    public async Task With_no_inbox_named_it_is_not_a_mailbox_and_held_as_its_own_provider_when_it_is()
    {
        Assert.Null(Inbox(new Wire((_, _) => Wire.Json(200, "{}")), inbox: " ").Address);
        var inbox = Inbox(new Wire((_, _) => Wire.Json(200, "{}")));
        Assert.Equal(("quotes@example.com", Source.Inbox, Outbound.ResendInbox), (inbox.Address, inbox.Source, inbox.Provider));
    }
}
