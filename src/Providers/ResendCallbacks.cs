using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Domain.Communications;
using Microsoft.Extensions.Options;

namespace Providers;

public enum CallbackKind
{
    /// <summary>No secret is configured: we cannot tell who is calling.</summary>
    NotConfigured,
    /// <summary>The signature does not match, or the call is too old: not from Resend.</summary>
    NotAuthentic,
    /// <summary>From Resend, and nothing we track (an open, a click, a contact event).</summary>
    Ignored,
    /// <summary>A report about an email.</summary>
    Report,
}

public sealed record Callback(CallbackKind Kind, EmailSeen? Seen = null);

/// <summary>Resend's webhook calls: checks each is Resend's (they are signed the Svix way) and translates it into
/// our words. Decides nothing.</summary>
public sealed class ResendCallbacks(IOptionsMonitor<ProviderOptions> options, TimeProvider clock)
{
    /// <summary>How old or how far ahead a call's timestamp may be, so a captured call cannot be played back later.</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <param name="body">The request body exactly as it arrived: the signature is over these bytes.</param>
    public Callback Read(string body, string? id, string? timestamp, string? signatures)
    {
        var secret = options.CurrentValue.Resend.WebhookSecret;
        if (string.IsNullOrWhiteSpace(secret)) return new(CallbackKind.NotConfigured);
        if (!Authentic(secret, body, id, timestamp, signatures, clock.GetUtcNow())) return new(CallbackKind.NotAuthentic);

        try
        {
            using var parsed = JsonDocument.Parse(body);
            return Report(parsed.RootElement) is { } seen ? new(CallbackKind.Report, seen) : new(CallbackKind.Ignored);
        }
        catch (JsonException) { return new(CallbackKind.Ignored); }
    }

    /// <summary>The signed content is "id.timestamp.body", HMAC-SHA256 under the secret's bytes (base64 after
    /// "whsec_"); the header holds one or more "v1,base64" signatures, space-separated.</summary>
    internal static bool Authentic(string secret, string body, string? id, string? timestamp, string? signatures, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(signatures)) return false;
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        if ((now - DateTimeOffset.FromUnixTimeSeconds(seconds)).Duration() > Tolerance) return false;

        byte[] key;
        try { key = Convert.FromBase64String(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret); }
        catch (FormatException) { return false; }
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}"));

        foreach (var signature in signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!signature.StartsWith("v1,", StringComparison.Ordinal)) continue;
            byte[] given;
            try { given = Convert.FromBase64String(signature[3..]); }
            catch (FormatException) { continue; }
            if (CryptographicOperations.FixedTimeEquals(given, expected)) return true;
        }
        return false;
    }

    /// <summary>An email event as a report, or null for an event we do not track.</summary>
    internal static EmailSeen? Report(JsonElement call)
    {
        if (call.ValueKind != JsonValueKind.Object || Word(call, "type") is not { } type) return null;
        EmailEvent? what = type switch
        {
            "email.sent" => EmailEvent.Sent,
            "email.delivered" => EmailEvent.Delivered,
            "email.delivery_delayed" => EmailEvent.Delayed,
            "email.bounced" => EmailEvent.Bounced,
            "email.complained" => EmailEvent.Complained,
            "email.failed" => EmailEvent.Failed,
            "email.suppressed" => EmailEvent.Suppressed,
            _ => null,
        };
        if (what is null || !call.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
        if (Word(data, "email_id") is not { } emailId) return null;
        var at = DateTimeOffset.TryParse(Word(call, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when)
            ? when.ToUniversalTime() : (DateTimeOffset?)null;
        if (at is null) return null;

        var (permanent, detail) = (false, (string?)null);
        if (data.TryGetProperty("bounce", out var bounce) && bounce.ValueKind == JsonValueKind.Object)
        {
            permanent = string.Equals(Word(bounce, "type"), "Permanent", StringComparison.OrdinalIgnoreCase);
            detail = string.Join(": ", new[] { Word(bounce, "type"), Word(bounce, "subType"), Word(bounce, "message") }.Where(w => w is not null));
        }
        else if (data.TryGetProperty("failed", out var failed) && failed.ValueKind == JsonValueKind.Object) detail = Word(failed, "reason");
        else if (data.TryGetProperty("suppressed", out var suppressed) && suppressed.ValueKind == JsonValueKind.Object)
            detail = string.Join(": ", new[] { Word(suppressed, "type"), Word(suppressed, "message") }.Where(w => w is not null));

        return new EmailSeen(emailId, what.Value, at.Value, permanent, string.IsNullOrWhiteSpace(detail) ? null : detail,
            MailThread.Seen(Word(data, "message_id"), null, null)?.MessageId);
    }

    private static string? Word(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
}
