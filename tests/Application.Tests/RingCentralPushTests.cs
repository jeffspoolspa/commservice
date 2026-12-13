using System.Text.Json;
using Application.Ingesting;
using Providers;

namespace Application.Tests;

/// <summary>RingCentral's push against a scripted HTTP stack. The shapes are from RingCentral's guides.</summary>
public class RingCentralPushTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private const string Address = "https://comms.test/v1/hooks/ringcentral";

    private static RingCentralPush Push(Wire wire, string? word = "our-word")
    {
        var options = new Monitor<ProviderOptions>(new() { RingCentral = { ClientId = "id", ClientSecret = "secret", Jwt = "jwt", Server = "https://rc.test", HookToken = word } });
        var clock = new Clock(Noon);
        var session = new RingCentralSession(wire, options, clock);
        return new RingCentralPush(wire, session, new RingCentralHistory(wire, session, clock), options, clock);
    }

    /// <summary>Answers the sign-in and the list of extensions; the rest is the test's.</summary>
    private static Wire Carrier(Func<HttpRequestMessage, string, HttpResponseMessage?> answer) => new((request, body) =>
        request.RequestUri!.AbsolutePath switch
        {
            "/restapi/oauth/token" => Wire.Json(200, """{"access_token":"tok","expires_in":3600}"""),
            "/restapi/v1.0/account/~/extension" => Wire.Json(200, """{"records":[{"id":101},{"id":102}]}"""),
            _ => answer(request, body) ?? throw new InvalidOperationException($"{request.Method} {request.RequestUri.PathAndQuery}"),
        });

    private static bool Is(HttpRequestMessage request, string method, string path) =>
        request.Method.Method == method && request.RequestUri!.AbsolutePath == path;

    [Theory]
    [InlineData("""{"event":"/restapi/v1.0/account/1/extension/2/message-store/instant?type=SMS","body":{"id":"9"}}""", PushKind.Texts)]
    [InlineData("""{"event":"/restapi/v1.0/account/1/telephony/sessions","body":{"parties":[{"status":{"code":"Disconnected"}}]}}""", PushKind.CallEnded)]
    [InlineData("""{"event":"/restapi/v1.0/account/1/telephony/sessions","body":{"parties":[{"status":{"code":"Answered"}}]}}""", PushKind.CallMoved)]
    [InlineData("""{"event":"/restapi/v1.0/account/1/presence"}""", PushKind.Ignored)]
    [InlineData("not json", PushKind.Ignored)]
    public void A_call_is_read_for_its_kind_alone(string body, PushKind kind) =>
        Assert.Equal(kind, Push(Carrier((_, _) => null)).Read(body, "our-word"));

    [Fact]
    public void A_call_without_our_word_is_not_the_carriers()
    {
        var push = Push(Carrier((_, _) => null));
        const string text = """{"event":"/restapi/v1.0/account/1/extension/2/message-store/instant?type=SMS"}""";
        Assert.Equal(PushKind.NotAuthentic, push.Read(text, null));
        Assert.Equal(PushKind.NotAuthentic, push.Read(text, "another-word"));
        Assert.Equal(PushKind.NotConfigured, Push(Carrier((_, _) => null), word: " ").Read(text, "our-word"));
    }

    [Fact]
    public async Task With_no_subscription_one_is_asked_for_every_extensions_texts_and_the_calls()
    {
        var wire = Carrier((request, _) =>
            Is(request, "GET", "/restapi/v1.0/subscription") ? Wire.Json(200, """{"records":[]}""")
            : Is(request, "POST", "/restapi/v1.0/subscription") ? Wire.Json(200, """{"id":"s-1","status":"Active"}""") : null);

        var (on, said) = await Push(wire).Ensure(Address, default);

        Assert.True(on);
        Assert.Equal("subscribed to texts of every extension and calls", said);
        using var asked = JsonDocument.Parse(wire.Sent.Single(s => s.Request.Method == HttpMethod.Post && s.Request.RequestUri!.AbsolutePath.EndsWith("/subscription")).Body);
        Assert.Equal(
        [
            "/restapi/v1.0/account/~/extension/101/message-store/instant?type=SMS",
            "/restapi/v1.0/account/~/extension/102/message-store/instant?type=SMS",
            "/restapi/v1.0/account/~/telephony/sessions",
        ], asked.RootElement.GetProperty("eventFilters").EnumerateArray().Select(f => f.GetString()));
        var mode = asked.RootElement.GetProperty("deliveryMode");
        Assert.Equal(("WebHook", Address, "our-word"),
            (mode.GetProperty("transportType").GetString(), mode.GetProperty("address").GetString(), mode.GetProperty("verificationToken").GetString()));
        Assert.DoesNotContain("our-word", said);
    }

    [Fact]
    public async Task What_the_carrier_refuses_is_left_out_and_said()
    {
        var wire = Carrier((request, body) =>
            Is(request, "GET", "/restapi/v1.0/subscription") ? Wire.Json(200, """{"records":[]}""")
            : !Is(request, "POST", "/restapi/v1.0/subscription") ? null
            : body.Contains("telephony") ? Wire.Json(403, """{"errorCode":"SUB-505","message":"No permission for the filter"}""")
            : Wire.Json(200, """{"id":"s-1"}"""));

        var (on, said) = await Push(wire).Ensure(Address, default);

        Assert.True(on);
        Assert.Equal("subscribed to texts of every extension (refused: texts of every extension and calls: 403 SUB-505 No permission for the filter)", said);
    }

    [Fact]
    public async Task A_live_subscription_far_from_its_end_is_kept_and_nothing_is_asked()
    {
        var wire = Carrier((request, _) => Is(request, "GET", "/restapi/v1.0/subscription") ? Wire.Json(200, """
            {"records":[
              {"id":"s-1","status":"Active","expirationTime":"2026-12-15T12:00:00Z","deliveryMode":{"transportType":"WebHook","address":"ADDR"}},
              {"id":"other","status":"Active","expirationTime":"2026-12-15T12:00:00Z","deliveryMode":{"transportType":"WebHook","address":"https://someone.else/hook"}}]}
            """.Replace("ADDR", Address)) : null);

        var (on, said) = await Push(wire).Ensure(Address, default);

        Assert.True(on);
        Assert.StartsWith("subscription kept", said);
        Assert.DoesNotContain(wire.Sent, s => s.Request.Method != HttpMethod.Get && !s.Request.RequestUri!.AbsolutePath.EndsWith("/oauth/token"));
    }

    [Fact]
    public async Task Near_its_end_it_is_renewed_and_one_the_carrier_stopped_calling_is_taken_away()
    {
        var wire = Carrier((request, _) =>
            Is(request, "GET", "/restapi/v1.0/subscription") ? Wire.Json(200, """
                {"records":[
                  {"id":"dead","status":"Blacklisted","deliveryMode":{"transportType":"WebHook","address":"ADDR"}},
                  {"id":"s-1","status":"Active","expirationTime":"2026-12-11T12:00:00Z","deliveryMode":{"transportType":"WebHook","address":"ADDR"}}]}
                """.Replace("ADDR", Address))
            : Is(request, "DELETE", "/restapi/v1.0/subscription/dead") ? Wire.Json(204, "")
            : Is(request, "POST", "/restapi/v1.0/subscription/s-1/renew") ? Wire.Json(200, """{"id":"s-1"}""") : null);

        var (on, said) = await Push(wire).Ensure(Address, default);

        Assert.Equal((true, "subscription renewed"), (on, said));
        Assert.Contains(wire.Sent, s => Is(s.Request, "DELETE", "/restapi/v1.0/subscription/dead"));
    }

    [Fact]
    public async Task Without_our_word_the_carrier_is_asked_nothing()
    {
        var wire = Carrier((_, _) => null);
        var (on, _) = await Push(wire, word: null).Ensure(Address, default);
        Assert.False(on);
        Assert.Empty(wire.Sent);
    }
}

public class SyncSignalTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static TimeSpan S(int seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void A_read_asked_for_is_due_after_its_wait_and_only_once()
    {
        var clock = new Clock(Noon);
        var signal = new SyncSignal(clock);
        var asked = signal.Asked;

        signal.Ask(Quick.Texts, S(1));

        Assert.True(asked.IsCompleted);
        Assert.Equal(Noon + S(1), signal.Next);
        Assert.Empty(signal.Due());
        clock.Now = Noon + S(1);
        Assert.Equal([Quick.Texts], signal.Due());
        Assert.Empty(signal.Due());
        Assert.Null(signal.Next);
    }

    [Fact]
    public void A_burst_of_asks_is_one_read()
    {
        var clock = new Clock(Noon);
        var signal = new SyncSignal(clock);
        for (var i = 0; i < 5; i++) { signal.Ask(Quick.Texts, S(1)); clock.Now += TimeSpan.FromMilliseconds(300); }

        clock.Now = Noon + S(5);
        Assert.Equal([Quick.Texts], signal.Due());
        Assert.Null(signal.Next);
    }

    [Fact]
    public void Two_reads_of_one_history_are_kept_apart_and_another_history_is_not_held_back()
    {
        var clock = new Clock(Noon);
        var signal = new SyncSignal(clock);
        signal.Ask(Quick.Texts, S(0));
        Assert.Equal([Quick.Texts], signal.Due());

        clock.Now = Noon + S(2);
        signal.Ask(Quick.Texts, S(1));
        signal.Ask(Quick.Calls, S(1));

        clock.Now = Noon + S(3);
        Assert.Equal([Quick.Calls], signal.Due());
        Assert.Equal(Noon + SyncSignal.Apart, signal.Next);
        clock.Now = Noon + SyncSignal.Apart;
        Assert.Equal([Quick.Texts], signal.Due());
    }

    [Fact]
    public void A_call_that_ended_is_read_twice_and_a_round_clears_what_was_owed()
    {
        var clock = new Clock(Noon);
        var signal = new SyncSignal(clock);
        signal.Ask(Quick.Calls, S(15), S(75));

        clock.Now = Noon + S(15);
        Assert.Equal([Quick.Calls], signal.Due());
        Assert.Equal(Noon + S(75), signal.Next);

        clock.Now = Noon + S(80);
        signal.RoundRan();
        Assert.Empty(signal.Due());
        Assert.Null(signal.Next);
    }
}
