using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Domain.Communications;
using Domain.Sources;
using Providers;

namespace Application.Tests;

/// <summary>The Gmail reader against a scripted HTTP stack. Shapes are Gmail's documented ones, not a live mailbox.</summary>
public class GmailMailboxTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Window Day = new(Noon.AddDays(-1), Noon);
    private static readonly RSA Key = RSA.Create(2048);

    private static GmailMailbox Mailbox(Wire wire, string? key = null) => new(wire, new Monitor<ProviderOptions>(new()
    {
        Gmail = { Mailbox = "Inbox@Example.com", ServiceAccountEmail = "reader@project.iam.example", PrivateKey = key ?? Key.ExportPkcs8PrivateKeyPem().Replace("\n", "\\n"),
            BaseUrl = "https://gmail.test", TokenUrl = "https://token.test/token" },
    }), new Clock(Noon));

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Message(string id, string labels = "\"INBOX\"") => $$"""
        {"id":"{{id}}","threadId":"t","labelIds":[{{labels}}],"internalDate":"{{Noon.AddHours(-1).ToUnixTimeMilliseconds()}}",
         "payload":{"mimeType":"multipart/mixed","headers":[
            {"name":"From","value":"\"Jones, Pat\" <Pat@Example.com>"},{"name":"To","value":"Inbox <inbox@example.com>, sam@example.com"},
            {"name":"Cc","value":"kim@example.com"},{"name":"Subject","value":"Question about my bill"},{"name":"Message-ID","value":"<abc@mail.example.com>"}],
          "parts":[
            {"mimeType":"multipart/alternative","filename":"","parts":[
              {"mimeType":"text/plain","filename":"","body":{"data":"{{B64("Hello there")}}"} },
              {"mimeType":"text/html","filename":"","body":{"data":"{{B64("<p>Hello thére</p>")}}"} }]},
            {"mimeType":"text/plain","filename":"notes.txt","body":{"attachmentId":"A1"} }]} }
        """;

    private static async Task<List<MailSeen>> All(IAsyncEnumerable<MailSeen> items)
    {
        var all = new List<MailSeen>();
        await foreach (var item in items) all.Add(item);
        return all;
    }

    [Fact]
    public void A_gmail_message_is_read_in_our_words_without_its_attachments()
    {
        var seen = GmailMailbox.Message(JsonDocument.Parse(Message("m-1")).RootElement)!;

        Assert.Equal(("m-1", false, "Pat@Example.com", "Jones, Pat", "Question about my bill", "<p>Hello thére</p>", "Hello there", Noon.AddHours(-1)),
            (seen.ProviderId, seen.InSent, seen.From, seen.FromName, seen.Subject, seen.Html, seen.Text, seen.At));
        Assert.Equal(["inbox@example.com", "sam@example.com"], seen.To);
        Assert.Equal(["kim@example.com"], seen.Cc);
        Assert.Equal("<abc@mail.example.com>", seen.Thread!.MessageId);
        Assert.Empty(seen.Thread.Answers);
    }

    [Fact]
    public void A_reply_says_what_it_answers()
    {
        var reply = Message("m-1").Replace("""{"name":"Message-ID",""", """
            {"name":"In-Reply-To","value":"<two@x>"},{"name":"References","value":"<one@x> <two@x>"},{"name":"Message-Id",
            """);
        Assert.Equal(["<one@x>", "<two@x>"], GmailMailbox.Message(JsonDocument.Parse(reply).RootElement)!.Thread!.Answers);
    }

    [Theory]
    [InlineData("\"SENT\"", true)]
    [InlineData("\"INBOX\",\"UNREAD\"", false)]
    public void A_message_filed_as_sent_says_so(string labels, bool inSent) =>
        Assert.Equal(inSent, GmailMailbox.Message(JsonDocument.Parse(Message("m-1", labels)).RootElement)!.InSent);

    [Theory]
    [InlineData("\"DRAFT\"")]
    [InlineData("\"CHAT\"")]
    public void A_draft_or_a_chat_is_not_mail(string labels) =>
        Assert.Null(GmailMailbox.Message(JsonDocument.Parse(Message("m-1", labels)).RootElement));

    [Fact]
    public async Task It_signs_in_as_the_mailbox_to_read_only_and_reads_each_page()
    {
        var wire = new Wire((request, _) => request.RequestUri!.Host == "token.test" ? Wire.Json(200, """{"access_token":"tok","expires_in":3600}""")
            : request.RequestUri.AbsolutePath.EndsWith("/messages") ? (request.RequestUri.Query.Contains("pageToken=p2")
                ? Wire.Json(200, """{"messages":[{"id":"m-2"}]}""") : Wire.Json(200, """{"messages":[{"id":"m-1"}],"nextPageToken":"p2"}"""))
            : Wire.Json(200, Message(request.RequestUri.AbsolutePath.Split('/')[^1])));

        var seen = await All(Mailbox(wire).Read(Day, default));

        Assert.Equal(["m-1", "m-2"], seen.Select(m => m.ProviderId));
        Assert.Equal(5, wire.Sent.Count);       // one token, two lists, two messages
        var assertion = Uri.UnescapeDataString(wire.Sent[0].Body.Split("assertion=")[1]).Split('.');
        var claim = JsonDocument.Parse(Convert.FromBase64String(assertion[1].Replace('-', '+').Replace('_', '/').PadRight(assertion[1].Length + (4 - assertion[1].Length % 4) % 4, '='))).RootElement;
        Assert.Equal(("reader@project.iam.example", "Inbox@Example.com", "https://www.googleapis.com/auth/gmail.readonly", "https://token.test/token"),
            (claim.GetProperty("iss").GetString(), claim.GetProperty("sub").GetString(), claim.GetProperty("scope").GetString(), claim.GetProperty("aud").GetString()));
        var signature = Convert.FromBase64String(assertion[2].Replace('-', '+').Replace('_', '/').PadRight(assertion[2].Length + (4 - assertion[2].Length % 4) % 4, '='));
        Assert.True(Key.VerifyData(Encoding.ASCII.GetBytes($"{assertion[0]}.{assertion[1]}"), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var list = wire.Sent[1].Request;
        Assert.Equal($"?q=after%3A{Day.From.ToUnixTimeSeconds()}%20before%3A{Day.To.ToUnixTimeSeconds() + 1}&maxResults=100", list.RequestUri!.Query);
        Assert.Equal(("GET", "Bearer tok"), (list.Method.Method, list.Headers.Authorization!.ToString()));
        Assert.All(wire.Sent.Skip(1), sent => Assert.Equal(HttpMethod.Get, sent.Request.Method));     // it only ever reads
    }

    [Theory]
    [InlineData(404, """{"error":{"code":404,"status":"NOT_FOUND","message":"Requested entity was not found."}}""")]
    [InlineData(400, """{"error":{"code":400,"status":"FAILED_PRECONDITION","message":"Precondition check failed."}}""")]
    public async Task A_message_gmail_lists_but_will_not_hand_over_is_passed_by(int status, string answer)
    {
        var wire = new Wire((request, _) => request.RequestUri!.Host == "token.test" ? Wire.Json(200, """{"access_token":"tok"}""")
            : request.RequestUri.AbsolutePath.EndsWith("/messages") ? Wire.Json(200, """{"messages":[{"id":"m-1"},{"id":"m-2"},{"id":"m-3"}]}""")
            : request.RequestUri.AbsolutePath.EndsWith("/m-2") ? Wire.Json(status, answer)
            : Wire.Json(200, Message(request.RequestUri.AbsolutePath.Split('/')[^1])));

        Assert.Equal(["m-1", "m-3"], (await All(Mailbox(wire).Read(Day, default))).Select(m => m.ProviderId));
    }

    [Fact]
    public async Task Any_other_refusal_of_a_message_stops_the_read_with_gmails_one_word_reason()
    {
        var wire = new Wire((request, _) => request.RequestUri!.Host == "token.test" ? Wire.Json(200, """{"access_token":"tok"}""")
            : request.RequestUri.AbsolutePath.EndsWith("/messages") ? Wire.Json(200, """{"messages":[{"id":"m-1"}]}""")
            : Wire.Json(400, """{"error":{"code":400,"status":"INVALID_ARGUMENT","message":"bad id for pat@example.com"}}"""));
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => All(Mailbox(wire).Read(Day, default)));
        Assert.Equal("gmail 400 INVALID_ARGUMENT reading a message", failed.Message);
    }

    [Fact]
    public async Task A_sign_in_google_refuses_stops_the_read_and_says_why()
    {
        var wire = new Wire((_, _) => Wire.Json(401, """{"error":"unauthorized_client","error_description":"Client is unauthorized to retrieve access tokens"}"""));
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => All(Mailbox(wire).Read(Day, default)));
        Assert.Equal("gmail sign-in 401: unauthorized_client", failed.Message);
    }

    [Fact]
    public async Task A_refusal_to_read_names_nothing_from_the_mailbox()
    {
        var wire = new Wire((request, _) => request.RequestUri!.Host == "token.test" ? Wire.Json(200, """{"access_token":"tok"}""")
            : Wire.Json(403, """{"error":{"message":"denied for pat@example.com"}}"""));
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => All(Mailbox(wire).Read(Day, default)));
        Assert.Equal("gmail 403 reading messages", failed.Message);
    }

    [Fact]
    public async Task With_no_key_or_a_key_that_is_not_one_nothing_is_asked()
    {
        var wire = new Wire((_, _) => Wire.Json(200, "{}"));
        Assert.Equal("Providers:Gmail:PrivateKey is not a private key",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => All(Mailbox(wire, "not a key").Read(Day, default)))).Message);
        Assert.Equal("Providers:Gmail needs Mailbox, ServiceAccountEmail and PrivateKey",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => All(Mailbox(wire, " ").Read(Day, default)))).Message);
        Assert.Empty(wire.Sent);
        Assert.Equal("inbox@example.com", Mailbox(wire).Address);
    }
}
