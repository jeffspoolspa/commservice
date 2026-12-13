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
    public GmailOptions Gmail { get; set; } = new();
    public OpenAiOptions OpenAI { get; set; } = new();
}

/// <summary>Who transcribes call recordings. Without a key nothing is transcribed.</summary>
public sealed class OpenAiOptions
{
    public string? ApiKey { get; set; }
    public string BaseUrl { get; set; } = "https://api.openai.com";
    public string Model { get; set; } = "gpt-4o-transcribe-diarize";
}

/// <summary>The mailbox we read, through a Google service account the Workspace admin has allowed to read mail
/// (domain-wide delegation, scope gmail.readonly). Nothing is ever sent or changed through it.</summary>
public sealed class GmailOptions
{
    /// <summary>The address of the mailbox to read.</summary>
    public string? Mailbox { get; set; }
    /// <summary>The service account's client_email.</summary>
    public string? ServiceAccountEmail { get; set; }
    /// <summary>The service account's private_key (PEM). Newlines may be given as the two characters \n.</summary>
    public string? PrivateKey { get; set; }
    public string BaseUrl { get; set; } = "https://gmail.googleapis.com";
    public string TokenUrl { get; set; } = "https://oauth2.googleapis.com/token";
}

public sealed class ResendOptions
{
    public string? ApiKey { get; set; }
    public string BaseUrl { get; set; } = "https://api.resend.com";
    /// <summary>The signing secret of the webhook Resend calls us on (whsec_…). Without it every callback is refused.</summary>
    public string? WebhookSecret { get; set; }
    /// <summary>The address of an inbox Resend keeps for us, read like a mailbox. Empty: none. Reading it needs a
    /// key that may read, not only send.</summary>
    public string? Inbox { get; set; }
}

public sealed class RingCentralOptions
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    /// <summary>The JWT of the RingCentral user that owns the line texts go from.</summary>
    public string? Jwt { get; set; }
    /// <summary>A word of our own making that RingCentral sends back with each call to <c>/v1/hooks/ringcentral</c>,
    /// so we know the call is its. Without it RingCentral is not asked to call us.</summary>
    public string? HookToken { get; set; }
    public string Server { get; set; } = "https://platform.ringcentral.com";
}

/// <summary>How the transcripts of calls are read (section <c>Digest</c>). Nothing here is a secret: the reader's
/// key is <see cref="OpenAiOptions.ApiKey"/>.</summary>
public sealed class DigestOptions
{
    public const string Section = "Digest";

    /// <summary>The business whose calls these are, as the reader should know it. Its people are "us".</summary>
    public string Us { get; set; } = "";

    /// <summary>The topics a call may be given. "other" is always allowed. Empty: the reader names topics freely.</summary>
    public string[] Topics { get; set; } = [];

    public string Model { get; set; } = "gpt-5.4-mini";

    /// <summary>How hard the reader thinks ("minimal", "low", "medium", "high"). Empty: not said, for a model that takes no such word.</summary>
    public string Effort { get; set; } = "low";
}
