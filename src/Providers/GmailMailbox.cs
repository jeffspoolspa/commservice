using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Domain.Sources;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>The Gmail mailbox, read only. A Google service account signs in as the mailbox (the Workspace admin
/// allows that, for reading mail and nothing else); messages are listed by time and fetched whole. Translates
/// Gmail's shape into ours and decides nothing.</summary>
public sealed class GmailMailbox(IHttpClientFactory clients, IOptionsMonitor<ProviderOptions> options, TimeProvider clock) : IMailbox
{
    public const string Client = "gmail";
    private const string Scope = "https://www.googleapis.com/auth/gmail.readonly";
    private const int Patience = 5;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Token, DateTimeOffset Expires)? _token;

    public string? Address => options.CurrentValue.Gmail.Mailbox is { Length: > 0 } address ? address.Trim().ToLowerInvariant() : null;

    public async IAsyncEnumerable<MailSeen> Read(Window window, [EnumeratorCancellation] CancellationToken ct)
    {
        var root = $"{options.CurrentValue.Gmail.BaseUrl.TrimEnd('/')}/gmail/v1/users/me/messages";
        // Gmail takes whole seconds since 1970 in a search; spam and trash are left out unless asked for.
        var query = Uri.EscapeDataString($"after:{window.From.ToUnixTimeSeconds()} before:{window.To.ToUnixTimeSeconds() + 1}");
        string? page = null;
        do
        {
            using var list = (await Get($"{root}?q={query}&maxResults=100{(page is null ? "" : $"&pageToken={Uri.EscapeDataString(page)}")}", "messages", ct))!;
            if (list.RootElement.TryGetProperty("messages", out var ids) && ids.ValueKind == JsonValueKind.Array)
                foreach (var entry in ids.EnumerateArray())
                {
                    if (Word(entry, "id") is not { } id) continue;
                    // A message Gmail lists but will not hand over (gone since the list, or one it holds in a state
                    // it refuses to serve) is passed by: one such message must not stop the mailbox being read.
                    using var message = await Get($"{root}/{Uri.EscapeDataString(id)}?format=full", "a message", ct, passable: true);
                    if (message is not null && Message(message.RootElement) is { } seen) yield return seen;
                }
            page = Word(list.RootElement, "nextPageToken");
        } while (page is not null);
    }

    /// <summary>One Gmail message in our words, or null for what is not mail that was sent or received (a draft, a
    /// chat), or has nothing to hold it by.</summary>
    internal static MailSeen? Message(JsonElement message)
    {
        if (Word(message, "id") is not { } id) return null;
        var labels = message.TryGetProperty("labelIds", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(l => l.GetString()).ToHashSet() : [];
        if (labels.Contains("DRAFT") || labels.Contains("CHAT")) return null;
        if (!long.TryParse(Word(message, "internalDate"), NumberStyles.None, CultureInfo.InvariantCulture, out var millis)) return null;
        if (!message.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (payload.TryGetProperty("headers", out var given) && given.ValueKind == JsonValueKind.Array)
            foreach (var header in given.EnumerateArray())
                if (Word(header, "name") is { } name && Word(header, "value") is { } value) headers.TryAdd(name, value);

        var from = People(headers.GetValueOrDefault("From")).FirstOrDefault();
        var (html, text) = (new StringBuilder(), new StringBuilder());
        Bodies(payload, html, text);
        return new MailSeen(id, labels.Contains("SENT"), from?.Address, from?.DisplayName,
            [.. People(headers.GetValueOrDefault("To")).Select(p => p.Address)],
            [.. People(headers.GetValueOrDefault("Cc")).Select(p => p.Address)],
            headers.GetValueOrDefault("Subject") ?? "", html.Length > 0 ? html.ToString() : null,
            text.Length > 0 ? text.ToString() : null, DateTimeOffset.FromUnixTimeMilliseconds(millis),
            MailThread.Seen(headers.GetValueOrDefault("Message-ID"), headers.GetValueOrDefault("References"), headers.GetValueOrDefault("In-Reply-To")));
    }

    /// <summary>The message's own text and HTML, wherever in its parts they sit. Attachments are not read.</summary>
    private static void Bodies(JsonElement part, StringBuilder html, StringBuilder text)
    {
        var attached = Word(part, "filename") is { Length: > 0 };
        if (!attached && Word(part, "mimeType") is { } type && part.TryGetProperty("body", out var body) && Word(body, "data") is { } data)
        {
            if (type.Equals("text/html", StringComparison.OrdinalIgnoreCase)) html.Append(Decode(data));
            else if (type.Equals("text/plain", StringComparison.OrdinalIgnoreCase)) text.Append(Decode(data));
        }
        if (part.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            foreach (var inner in parts.EnumerateArray()) Bodies(inner, html, text);
    }

    private static string Decode(string base64Url)
    {
        var padded = base64Url.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(padded)); }
        catch (FormatException) { return ""; }
    }

    /// <summary>The people in an address header ("Pat" &lt;pat@example.com&gt;, sam@example.com).</summary>
    private static IEnumerable<MailAddress> People(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) yield break;
        var collection = new MailAddressCollection();
        var whole = true;
        try { collection.Add(header); }
        catch (FormatException) { whole = false; }
        if (whole) { foreach (var person in collection) yield return person; yield break; }
        // A header .NET will not take whole: take what it will, piece by piece.
        foreach (var piece in header.Split(','))
            if (MailAddress.TryCreate(piece.Trim(), out var person)) yield return person;
    }

    private static string? Reason(string body)
    {
        try
        {
            using var answer = JsonDocument.Parse(body);
            return answer.RootElement.ValueKind == JsonValueKind.Object && answer.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object && Word(error, "status") is { Length: > 0 and <= 40 } word
                && word.All(c => c is (>= 'A' and <= 'Z') or '_') ? word : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<JsonDocument?> Get(string url, string what, CancellationToken ct, bool passable = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            var token = await Token(ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await clients.CreateClient(Client).SendAsync(request, ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode) return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (status == 401 && attempt == 1) { _token = null; continue; }
            if (status == 429 && attempt <= Patience)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5 * attempt);
                await Task.Delay(wait < TimeSpan.FromMinutes(2) ? wait : TimeSpan.FromMinutes(2), clock, ct);
                continue;
            }
            // Gmail's own words can quote a message; they are not repeated. Its one-word reason (NOT_FOUND) is.
            var reason = Reason(await response.Content.ReadAsStringAsync(ct));
            if (passable && (status == 404 || (status == 400 && reason == "FAILED_PRECONDITION"))) return null;
            throw new InvalidOperationException($"gmail {status}{(reason is null ? "" : $" {reason}")} reading {what}");
        }
    }

    /// <summary>An access token for the mailbox: a claim signed with the service account's key, saying it acts as
    /// the mailbox to read mail, exchanged at Google for a token good for an hour.</summary>
    private async Task<string> Token(CancellationToken ct)
    {
        var settings = options.CurrentValue.Gmail;
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is { } held && held.Expires > clock.GetUtcNow()) return held.Token;
            if (string.IsNullOrWhiteSpace(settings.Mailbox) || string.IsNullOrWhiteSpace(settings.ServiceAccountEmail) ||
                string.IsNullOrWhiteSpace(settings.PrivateKey))
                throw new InvalidOperationException("Providers:Gmail needs Mailbox, ServiceAccountEmail and PrivateKey");

            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            var claim = Part(new { iss = settings.ServiceAccountEmail, sub = settings.Mailbox, scope = Scope, aud = settings.TokenUrl, iat = now, exp = now + 3600 });
            var unsigned = $"{Part(new { alg = "RS256", typ = "JWT" })}.{claim}";
            string assertion;
            try
            {
                using var key = RSA.Create();
                key.ImportFromPem(settings.PrivateKey.Replace("\\n", "\n"));
                assertion = $"{unsigned}.{Url(key.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
            }
            catch (Exception bad) when (bad is ArgumentException or CryptographicException)
            {
                throw new InvalidOperationException("Providers:Gmail:PrivateKey is not a private key");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, settings.TokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = assertion,
                }),
            };
            using var response = await clients.CreateClient(Client).SendAsync(request, ct);
            var payload = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                // Google's error names the cause (unauthorized_client: the admin has not allowed the account).
                string? error = null;
                try { using var said = JsonDocument.Parse(payload); error = Word(said.RootElement, "error"); } catch (JsonException) { }
                throw new InvalidOperationException($"gmail sign-in {(int)response.StatusCode}{(error is null ? "" : $": {error}")}");
            }
            using var parsed = JsonDocument.Parse(payload);
            var token = parsed.RootElement.GetProperty("access_token").GetString()!;
            var seconds = parsed.RootElement.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var whole) ? whole : 3600;
            _token = (token, clock.GetUtcNow().AddSeconds(seconds - 60));
            return token;
        }
        finally { _gate.Release(); }
    }

    private static string Part(object value) => Url(JsonSerializer.SerializeToUtf8Bytes(value));

    private static string Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? Word(JsonElement record, string name) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
}
