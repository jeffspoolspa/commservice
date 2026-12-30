using Application.Abstractions;
using Application.Threading;
using Domain.Communications;
using Domain.Suppressions;
using Microsoft.Extensions.Logging;

namespace Application.Callbacks;

public enum ReportOutcome { Unknown, Unchanged, Changed }

/// <summary>What the email provider tells us about an email after taking it: the email is brought up to date, and a
/// recipient that bounced hard, complained, or is on the provider's own list is suppressed.</summary>
public sealed class EmailReports(ILedger ledger, ISuppressions suppressions, ILogger<EmailReports> log)
{
    public async Task<ReportOutcome> Take(EmailSeen seen, CancellationToken ct)
    {
        // An email we did not send through this service (another system on the same account) is not ours to track.
        if (await ledger.FindByProvider(Outbound.Resend, seen.ProviderId, ct) is not { Channel: Channel.Email } held)
            return ReportOutcome.Unknown;

        var changed = false;
        var moved = Observed.Email(held, seen);
        var named = (moved ?? held).Named(seen.MessageId);
        if ((named ?? moved) is { } now) changed = await ledger.Swap(held, now, ct);
        if (named is not null && changed) await ledger.Thread(named, ct);
        if (SuppressionRules.Of(held, seen) is { } suppression)
        {
            // The report does not say which recipient it is about.
            if (Observed.SoleRecipient(held)) changed |= await suppressions.Add(suppression, ct);
            else log.LogWarning("communication {Communication}: {Event} reported, recipient not known among several; nobody suppressed",
                held.Id, seen.Event);
        }
        log.LogInformation("communication {Communication} email report {Event}: {Outcome}", held.Id, seen.Event,
            changed ? ReportOutcome.Changed : ReportOutcome.Unchanged);
        return changed ? ReportOutcome.Changed : ReportOutcome.Unchanged;
    }
}
