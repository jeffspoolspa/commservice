using System.Net.Http.Headers;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Domain.Sources;
using Providers;

namespace Application.Tests;

/// <summary>RingCentral's history against a scripted HTTP stack. The record shapes are from RingCentral's guides,
/// not from a live account.</summary>
public class RingCentralHistoryTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Window Day = new(Noon.AddDays(-1), Noon);

    private static (RingCentralHistory History, Clock Clock) Reader(Wire wire)
    {
        var options = new Monitor<ProviderOptions>(new() { RingCentral = { ClientId = "id", ClientSecret = "secret", Jwt = "jwt", Server = "https://rc.test" } });
        var clock = new Clock(Noon);
        return (new RingCentralHistory(wire, new RingCentralSession(wire, options, clock), clock), clock);
    }

    private static bool IsToken(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.EndsWith("/oauth/token");
    private static HttpResponseMessage Token() => Wire.Json(200, """{"access_token":"tok","expires_in":3600}""");

    private static async Task<List<T>> All<T>(IAsyncEnumerable<T> items)
    {
        var all = new List<T>();
        await foreach (var item in items) all.Add(item);
        return all;
    }

    [Fact]
    public void A_text_record_is_read_in_our_words()
    {
        var inbound = RingCentralHistory.Text(JsonDocument.Parse("""
            {"id":2412345678,"type":"SMS","direction":"Inbound","from":{"phoneNumber":"+19125550142"},
             "to":[{"phoneNumber":"+19125550100"}],"subject":"Thanks!","messageStatus":"Received",
             "creationTime":"2026-12-10T11:30:00.000Z","lastModifiedTime":"2026-12-10T11:30:02.000Z"}
            """).RootElement)!;
        var outbound = RingCentralHistory.Text(JsonDocument.Parse("""
            {"id":2412345679,"direction":"Outbound","from":{"phoneNumber":"+19125550100"},
             "to":[{"phoneNumber":"+19125550142"}],"subject":"On our way.","messageStatus":"DeliveryFailed",
             "creationTime":"2026-12-10T11:31:00.000Z"}
            """).RootElement)!;

        Assert.Equal(new TextSeen("2412345678", Direction.Inbound, "+19125550142", "+19125550100", "Thanks!",
            Noon.AddMinutes(-30), TextDelivery.Received, Noon.AddMinutes(-30).AddSeconds(2)), inbound);
        Assert.Equal((Direction.Outbound, TextDelivery.Failed, "+19125550142", (DateTimeOffset?)null),
            (outbound.Direction, outbound.Delivery, outbound.To, outbound.ChangedAt));
        Assert.Null(RingCentralHistory.Text(JsonDocument.Parse("""{"direction":"Inbound","subject":"no id"}""").RootElement));
    }

    [Theory]
    [InlineData("Queued", TextDelivery.Queued)]
    [InlineData("Sent", TextDelivery.Sent)]
    [InlineData("Delivered", TextDelivery.Delivered)]
    [InlineData("SendingFailed", TextDelivery.Failed)]
    [InlineData("SomethingNew", TextDelivery.Sent)]
    public void A_sent_texts_status_is_read_from_ringcentrals_word(string word, TextDelivery delivery) =>
        Assert.Equal(delivery, RingCentralHistory.Text(JsonDocument.Parse(
            $$"""{"id":1,"direction":"Outbound","messageStatus":"{{word}}","creationTime":"2026-12-10T11:31:00Z"}""").RootElement)!.Delivery);

    [Fact]
    public void A_call_record_is_read_in_our_words()
    {
        var call = RingCentralHistory.Call(JsonDocument.Parse("""
            {"id":"Abc123","sessionId":"99","startTime":"2026-12-10T10:00:00.000Z","duration":125,"type":"Voice",
             "direction":"Inbound","action":"Phone Call","result":"Accepted",
             "from":{"phoneNumber":"+19125550142","name":"Pat"},"to":{"extensionNumber":"101","name":"Front desk"},
             "recording":{"id":"rec-9","type":"Automatic"}}
            """).RootElement)!;

        Assert.Equal(new CallSeen("Abc123", Direction.Inbound, "+19125550142", "ext:101", Noon.AddHours(-2), 125, "Accepted", "rec-9"), call);
    }

    private static bool IsExtensions(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.EndsWith("/account/~/extension");
    private const string OneText = """{"records":[{"id":7,"direction":"Inbound","subject":"m","creationTime":"2026-12-10T11:00:00Z"}]}""";

    [Fact]
    public async Task Texts_are_asked_for_by_window_a_page_at_a_time_until_a_short_page()
    {
        var full = string.Join(",", Enumerable.Range(1, 100).Select(i =>
            $$"""{"id":{{i}},"direction":"Inbound","subject":"m","creationTime":"2026-12-10T11:00:00Z"}"""));
        var wire = new Wire((request, _) => IsToken(request) ? Token()
            : IsExtensions(request) ? Wire.Json(200, """{"records":[{"id":501,"type":"User"}]}""")
            : request.RequestUri!.Query.Contains("page=1") ? Wire.Json(200, $$"""{"records":[{{full}}]}""")
            : Wire.Json(200, """{"records":[{"id":101,"direction":"Inbound","subject":"m","creationTime":"2026-12-10T11:00:00Z"}]}"""));

        var seen = await All(Reader(wire).History.Read(Day, default));

        Assert.Equal(101, seen.Count);
        Assert.Equal(4, wire.Sent.Count);       // one token, the extensions, two pages
        Assert.Equal("?status=Enabled&perPage=100&page=1", wire.Sent[1].Request.RequestUri!.Query);
        var asked = wire.Sent[2].Request;
        Assert.Equal("/restapi/v1.0/account/~/extension/501/message-store", asked.RequestUri!.AbsolutePath);
        Assert.Equal("?messageType=SMS&availability=Alive&dateFrom=2026-12-09T12%3A00%3A00.000Z&dateTo=2026-12-10T12%3A00%3A00.000Z&perPage=100&page=1",
            asked.RequestUri.Query);
        Assert.Equal("Bearer tok", asked.Headers.Authorization!.ToString());
        Assert.Contains("page=2", wire.Sent[3].Request.RequestUri!.Query);
    }

    [Fact]
    public async Task Texts_are_read_from_every_extension_and_one_that_cannot_be_read_is_passed_by()
    {
        var wire = new Wire((request, _) => IsToken(request) ? Token()
            : IsExtensions(request) ? Wire.Json(200, """{"records":[{"id":501},{"id":502},{"id":503}]}""")
            : request.RequestUri!.AbsolutePath.Contains("/502/") ? Wire.Json(403, """{"message":"no"}""")
            : Wire.Json(200, OneText.Replace("\"id\":7", $"\"id\":{request.RequestUri.AbsolutePath.Split('/')[^2]}")));

        var (history, _) = Reader(wire);
        Assert.Equal(["501", "503"], (await All(history.Read(Day, default))).Select(t => t.ProviderId));
        await All(history.Read(Day, default));
        Assert.Single(wire.Sent, sent => IsExtensions(sent.Request));       // the list is kept for a while
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task When_the_list_of_extensions_is_refused_the_signed_in_users_texts_are_still_read(int status)
    {
        var wire = new Wire((request, _) => IsToken(request) ? Token()
            : IsExtensions(request) ? Wire.Json(status, """{"message":"no"}""") : Wire.Json(200, OneText));

        Assert.Single(await All(Reader(wire).History.Read(Day, default)));
        Assert.Equal("/restapi/v1.0/account/~/extension/~/message-store", wire.Sent[^1].Request.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task When_the_signed_in_users_own_texts_are_refused_the_read_fails()
    {
        var wire = new Wire((request, _) => IsToken(request) ? Token() : Wire.Json(403, """{"message":"no"}"""));
        var failed = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => All(Reader(wire).History.Read(Day, default)));
        Assert.Equal("ringcentral 403 reading /restapi/v1.0/account/~/extension/~/message-store", failed.Message);
    }

    [Fact]
    public async Task Calls_are_read_from_the_company_log()
    {
        var wire = new Wire((request, _) => IsToken(request) ? Token() : Wire.Json(200,
            """{"records":[{"id":"c-1","startTime":"2026-12-10T10:00:00Z","duration":30,"direction":"Outbound","result":"Call connected","from":{"phoneNumber":"+19125550100"},"to":{"phoneNumber":"+19125550142"}}]}"""));

        var seen = await All(((ICallLog)Reader(wire).History).Read(Day, default));

        Assert.Equal(("c-1", "Call connected", 30), (seen.Single().ProviderId, seen.Single().Result, seen.Single().DurationSeconds));
        Assert.Equal("/restapi/v1.0/account/~/call-log", wire.Sent[1].Request.RequestUri!.AbsolutePath);
        Assert.StartsWith("?type=Voice&view=Simple&dateFrom=", wire.Sent[1].Request.RequestUri!.Query);
    }

    [Fact]
    public async Task Told_to_slow_down_it_waits_as_long_as_it_is_told_and_asks_again()
    {
        var asks = 0;
        var wire = new Wire((request, _) =>
        {
            if (IsToken(request)) return Token();
            if (++asks > 1) return Wire.Json(200, """{"records":[]}""");
            var slow = Wire.Json(429, """{"errorCode":"CMN-301"}""");
            slow.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(20));
            return slow;
        });

        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(await All(((ICallLog)Reader(wire).History).Read(Day, default)));

        Assert.Equal(2, asks);
        Assert.True(started.ElapsedMilliseconds >= 1000, "it asked again inside the penalty");
    }

    [Fact]
    public async Task A_refusal_stops_the_read_and_names_no_customer()
    {
        var wire = new Wire((request, _) => IsToken(request) ? Token()
            : Wire.Json(403, """{"message":"no permission ReadCallLog for +19125550142"}"""));

        var failed = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => All(((ICallLog)Reader(wire).History).Read(Day, default)));

        Assert.Equal("ringcentral 403 reading /restapi/v1.0/account/~/call-log", failed.Message);
    }

    [Fact]
    public async Task A_token_gone_stale_is_bought_again_once()
    {
        var tokens = 0;
        var wire = new Wire((request, _) => IsToken(request) ? Wire.Json(200, $$"""{"access_token":"tok{{++tokens}}","expires_in":3600}""")
            : request.Headers.Authorization!.Parameter == "tok1" ? Wire.Json(401, "{}") : Wire.Json(200, """{"records":[]}"""));

        Assert.Empty(await All(Reader(wire).History.Read(Day, default)));
        Assert.Equal(2, tokens);
    }

    [Fact]
    public async Task With_ringcentral_not_configured_the_read_fails_and_nothing_is_asked()
    {
        var wire = new Wire((_, _) => Wire.Json(200, "{}"));
        var clock = new Clock(Noon);
        var history = new RingCentralHistory(wire, new RingCentralSession(wire, new Monitor<ProviderOptions>(new()), clock), clock);

        await Assert.ThrowsAsync<InvalidOperationException>(() => All(history.Read(Day, default)));
        Assert.Empty(wire.Sent);
    }
}
