using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Abstractions;
using Domain.Communications;
using Microsoft.Extensions.Options;

namespace Providers;

/// <summary>Resend over plain HTTP: POST /emails with a bearer key. Our key goes as Resend's Idempotency-Key, so
/// asking twice sends once.</summary>
public sealed class ResendEmailSender(IHttpClientFactory clients, IOptionsMonitor<ProviderOptions> options) : IEmailSender
{
    public const string Client = "resend";

    public async Task<ProviderAnswer> Send(Communication email, string providerKey, CancellationToken ct)
    {
        var content = (EmailContent)email.Content;
        var from = string.IsNullOrWhiteSpace(content.FromName) ? email.From : $"{content.FromName} <{email.From}>";
        var settings = options.CurrentValue;

        if (!string.IsNullOrWhiteSpace(settings.Outbox))
            return await Outbox.Write(settings.Outbox, email, "html",
                $"<!-- from: {from} | to: {email.To} | cc: {string.Join(", ", content.Cc)} | bcc: {string.Join(", ", content.Bcc)} | reply-to: {content.ReplyTo} | subject: {content.Subject} -->\n{content.Html}", ct);
        if (string.IsNullOrWhiteSpace(settings.Resend.ApiKey))
            return ProviderAnswer.NotTaken("Providers:Resend:ApiKey is not configured");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{settings.Resend.BaseUrl.TrimEnd('/')}/emails")
        {
            Content = JsonContent.Create(new
            {
                from,
                to = new[] { email.To },
                cc = content.Cc.Count > 0 ? content.Cc : null,
                bcc = content.Bcc.Count > 0 ? content.Bcc : null,
                reply_to = content.ReplyTo,
                subject = content.Subject,
                html = content.Html,
                text = content.Text,
                headers = content.Thread is { Answers.Count: > 0 } thread ? new Dictionary<string, string>
                {
                    ["In-Reply-To"] = thread.Answers[^1],
                    ["References"] = string.Join(' ', thread.Answers),
                } : null,
            }, options: Json),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Resend.ApiKey);
        request.Headers.Add("Idempotency-Key", providerKey);

        using var response = await clients.CreateClient(Client).SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        return ProviderAnswer.Of((int)response.StatusCode, Id(body), $"resend {(int)response.StatusCode}: {body}");
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static string? Id(string body)
    {
        try
        {
            using var parsed = JsonDocument.Parse(body);
            return parsed.RootElement.ValueKind == JsonValueKind.Object &&
                   parsed.RootElement.TryGetProperty("id", out var id) ? id.ToString() : null;
        }
        catch (JsonException) { return null; }
    }
}
