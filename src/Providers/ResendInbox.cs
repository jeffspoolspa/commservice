using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Domain.Sources;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>An inbox Resend keeps for us, read like a mailbox: its threads, and in each the messages that came in
/// or went out. Read only. Translates Resend's records into ours and decides nothing.</summary>
public sealed class ResendInbox(IHttpClientFactory clients, IOptionsMonitor<ProviderOptions> options) : IMailbox
{
    /// <summary>How many pages of threads one read follows: beyond this the inbox is not one this can keep up with.</summary>
    private const int Pages = 200;

    public string? Address => options.CurrentValue.Resend.Inbox?.Trim() is { Length: > 0 } address ? address.ToLowerInvariant() : null;
    public string Source => Domain.Sources.Source.Inbox;
    public string Provider => Outbound.ResendInbox;

    public async IAsyncEnumerable<MailSeen> Read(Window window, [EnumeratorCancellation] CancellationToken ct)
    {
        if (Address is not { } inbox) throw new InvalidOperationException("Providers:Resend needs Inbox");
        var root = $"{options.CurrentValue.Resend.BaseUrl.TrimEnd('/')}/inboxes/{Uri.EscapeDataString(inbox)}/threads";

        string? after = null;
        for (var page = 0; page < Pages; page++)
        {
            using var threads = await Get($"{root}?limit=100{(after is null ? "" : $"&after={Uri.EscapeDataString(after)}")}", "the inbox's threads", ct);
            var last = after;
            foreach (var thread in Items(threads.RootElement))
            {
                if (Word(thread, "id") is not { } id) continue;
                last = id;
                // A thread whose newest message is older than the window holds nothing of it.
                if (Time(thread, "received_at") is { } newest && newest < window.From) continue;
                await foreach (var seen in Thread($"{root}/{Uri.EscapeDataString(id)}/emails", inbox, window, ct)) yield return seen;
            }
            if (!More(threads.RootElement) || last == after) yield break;
            after = last;
        }
    }

    private async IAsyncEnumerable<MailSeen> Thread(string url, string inbox, Window window, [EnumeratorCancellation] CancellationToken ct)
    {
        string? after = null;
        for (var page = 0; page < Pages; page++)
        {
            using var emails = await Get($"{url}?limit=100{(after is null ? "" : $"&after={Uri.EscapeDataString(after)}")}", "a thread", ct);
            var last = after;
            foreach (var email in Items(emails.RootElement))
            {
                if (Word(email, "id") is not { } id) continue;
                last = id;
                if (Message(email, inbox) is { } seen && seen.At >= window.From && seen.At <= window.To) yield return seen;
            }
            if (!More(emails.RootElement) || last == after) yield break;
            after = last;
        }
    }

    /// <summary>One message of a thread in our words, or null when it has nothing to hold it by.</summary>
    internal static MailSeen? Message(JsonElement email, string inbox)
    {
        if (Word(email, "id") is not { } id) return null;
        if ((Time(email, "received_at") ?? Time(email, "created_at")) is not { } at) return null;
        var from = People(email, "from").FirstOrDefault();
        var outbound = string.Equals(Word(email, "direction"), "outbound", StringComparison.OrdinalIgnoreCase);
        return new MailSeen(id, outbound, from?.Address ?? (outbound ? inbox : null), string.IsNullOrWhiteSpace(from?.DisplayName) ? null : from!.DisplayName,
            [.. People(email, "to").Select(p => p.Address)], [.. People(email, "cc").Select(p => p.Address)],
            Word(email, "subject") ?? "", Word(email, "html") is { Length: > 0 } html ? html : null,
            Word(email, "text") is { Length: > 0 } text ? text : null, at,
            // Resend gives the email's own id here, not the ids of those before it.
            MailThread.Seen(Word(email, "message_id"), null, null));
    }

    /// <summary>The people of a field that is one address, or a list of them, each "pat@example.com" or
    /// "Pat &lt;pat@example.com&gt;".</summary>
    private static IEnumerable<MailAddress> People(JsonElement record, string name)
    {
        if (!record.TryGetProperty(name, out var value)) yield break;
        var given = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : null)
            : [value.ValueKind == JsonValueKind.String ? value.GetString() : null];
        foreach (var one in given)
            if (!string.IsNullOrWhiteSpace(one) && MailAddress.TryCreate(one, out var person)) yield return person;
    }

    private static IEnumerable<JsonElement> Items(JsonElement list) =>
        list.ValueKind == JsonValueKind.Object && list.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object) : [];

    private static bool More(JsonElement list) =>
        list.ValueKind == JsonValueKind.Object && list.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True;

    private async Task<JsonDocument> Get(string url, string what, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.CurrentValue.Resend.ApiKey)) throw new InvalidOperationException("Providers:Resend needs ApiKey");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.CurrentValue.Resend.ApiKey);
        using var response = await clients.CreateClient(ResendEmailSender.Client).SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            // Resend's sentence is not repeated; its one-word name for the refusal (restricted_api_key) is.
            throw new InvalidOperationException($"resend {(int)response.StatusCode}{Name(body)} reading {what}");
        try { return JsonDocument.Parse(body); }
        catch (JsonException) { throw new InvalidOperationException($"resend answered what could not be read, reading {what}"); }
    }

    private static string Name(string body)
    {
        try
        {
            using var answer = JsonDocument.Parse(body);
            return Word(answer.RootElement, "name") is { Length: > 0 and <= 60 } name && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? $" {name}" : "";
        }
        catch (JsonException) { return ""; }
    }

    private static string? Word(JsonElement record, string name) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Time(JsonElement record, string name) =>
        DateTimeOffset.TryParse(Word(record, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}
