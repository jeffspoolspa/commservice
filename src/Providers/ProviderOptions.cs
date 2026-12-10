namespace Providers;

/// <summary>What the providers need. Never a real value in the repo: user-secrets locally, Railway variables in
/// production (<c>Providers__Resend__ApiKey</c>, <c>Providers__RingCentral__Jwt</c>, …).</summary>
public sealed class ProviderOptions
{
    public const string Section = "Providers";

    /// <summary>A folder. When set, nothing is sent: each message is written there as a file, whatever keys are
    /// configured. For local runs and tests.</summary>
    public string? Outbox { get; set; }

    public ResendOptions Resend { get; set; } = new();
    public RingCentralOptions RingCentral { get; set; } = new();
}

public sealed class ResendOptions
{
    public string? ApiKey { get; set; }
    public string BaseUrl { get; set; } = "https://api.resend.com";
    /// <summary>The signing secret of the webhook Resend calls us on (whsec_…). Without it every callback is refused.</summary>
    public string? WebhookSecret { get; set; }
}

public sealed class RingCentralOptions
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    /// <summary>The JWT of the RingCentral user that owns the line texts go from.</summary>
    public string? Jwt { get; set; }
    public string Server { get; set; } = "https://platform.ringcentral.com";
}
