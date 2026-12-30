using Application.Abstractions;
using Domain.Communications;

namespace Application.Threading;

public static class Threads
{
    /// <summary>
    /// Puts an email we have just come to hold, or whose own id we have just learnt, in one thread with every email it
    /// meets. Emails are not seen in the order they were written, so it can bring together threads begun apart; the
    /// one that began first stands. Done after the email is written, so of two that meet the later always finds the
    /// other.
    /// </summary>
    public static async Task Thread(this ILedger ledger, Communication email, CancellationToken ct)
    {
        if (email.Content is not EmailContent { Thread: { } mail }) return;
        var threads = await ledger.ThreadsWith(mail, ct);
        // A thread's id is that of its first email, and ids sort by when the email was written.
        if (threads.Count > 1) await ledger.Join(threads.Min(), [.. threads.Where(t => t != threads.Min())], ct);
    }
}
