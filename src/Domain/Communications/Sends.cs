namespace Domain.Communications;

/// <summary>What to do with a send whose key was seen before.</summary>
public enum Replay
{
    /// <summary>The same key with another body: refused.</summary>
    Mismatch,
    /// <summary>The first request is still in flight.</summary>
    InProgress,
    /// <summary>Answer with the communication as it stands.</summary>
    Answer,
    /// <summary>Ask the provider again under the same key.</summary>
    RunAgain,
    /// <summary>In flight too long and not safe to ask again: it becomes Unconfirmed, and that is the answer.</summary>
    Abandon,
}

/// <summary>One key, one communication. A repeated request never sends a second message to a customer.</summary>
public static class Sends
{
    /// <summary>A Requested communication older than this lost its process: no answer is coming.</summary>
    public static readonly TimeSpan Abandoned = TimeSpan.FromMinutes(5);

    /// <summary>How long the email provider remembers a key (it says a day; we stop short of it).</summary>
    public static readonly TimeSpan EmailKeyMemory = TimeSpan.FromHours(23);

    /// <summary>
    /// A communication that went, or that was refused, answers as it stands. One the provider did not take
    /// (<see cref="Failure.ProviderNotTaken"/>) sent nothing, so it is asked again. One that may have gone is asked
    /// again only where the provider itself deduplicates on our key: the email provider does, for a day; the text
    /// carrier does not, so a text that may have gone is never sent twice. The caller sends a new key if it decides to.
    /// </summary>
    public static Replay Of(Communication held, string bodyHash, DateTimeOffset now)
    {
        if (held.Origin?.BodyHash != bodyHash) return Replay.Mismatch;
        var providerRemembers = held.Channel == Channel.Email && now - held.OccurredAt < EmailKeyMemory;
        return held.Status switch
        {
            Status.Requested => now - held.AttemptedAt <= Abandoned ? Replay.InProgress
                : providerRemembers ? Replay.RunAgain
                : Replay.Abandon,
            Status.Failed => held.Failure?.Code == Failure.ProviderNotTaken ? Replay.RunAgain : Replay.Answer,
            Status.Unconfirmed => providerRemembers ? Replay.RunAgain : Replay.Answer,
            // It went (Sent, Delivered), or it is not a send at all.
            _ => Replay.Answer,
        };
    }

    /// <summary>The key the provider deduplicates on: one per caller and key, so two callers that pick the same key
    /// never collide.</summary>
    public static string ProviderKey(string caller, string key) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{caller}\n{key}")))[..32];
}
