using System.Security.Cryptography;
using System.Text;
using Application.Abstractions;
using Domain.Notices;
using SharedKernel;

namespace Application.Notifying;

/// <summary>A caller's subscriptions: made, listed, removed. The secret is made here and shown once.</summary>
public sealed class Subscribing(ISubscriptions subscriptions, TimeProvider clock)
{
    public const int Most = 10;

    public static readonly Error NoSuchSubscription = Error.NotFound("not_found", "no such webhook");

    public async Task<Result<Subscription>> Add(string caller, string? url, IReadOnlyList<string>? events, bool insecure, CancellationToken ct)
    {
        if (Subscription.Problem(url, events, insecure) is { } problem) return Result.Failure<Subscription>(Errors.Invalid(problem));
        if ((await subscriptions.Of(caller, ct)).Count >= Most) return Result.Failure<Subscription>(Errors.Invalid($"at most {Most} webhooks per caller"));
        var subscription = new Subscription(Guid.CreateVersion7(clock.GetUtcNow()), caller, url!, [.. (events ?? []).Distinct()],
            "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)), clock.GetUtcNow());
        await subscriptions.Add(subscription, ct);
        return subscription;
    }

    public Task<IReadOnlyList<Subscription>> Of(string caller, CancellationToken ct) => subscriptions.Of(caller, ct);

    public async Task<Result> Remove(string caller, Guid id, CancellationToken ct) =>
        await subscriptions.Remove(caller, id, clock.GetUtcNow(), ct) ? Result.Success() : Result.Failure(NoSuchSubscription);
}

/// <summary>How a notice is signed, the way the Standard Webhooks specification says, so any of its libraries can
/// check one: HMAC-SHA256 over "id.timestamp.body" with the secret's bytes.</summary>
public static class WebhookSignature
{
    public static IReadOnlyDictionary<string, string> Headers(string secret, Guid id, DateTimeOffset at, string body)
    {
        var seconds = at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var key = Convert.FromBase64String(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret);
        var signature = Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{seconds}.{body}")));
        return new Dictionary<string, string> { ["webhook-id"] = id.ToString(), ["webhook-timestamp"] = seconds, ["webhook-signature"] = $"v1,{signature}" };
    }
}

/// <summary>How one round of delivering went.</summary>
public sealed record DeliveryRound(int Delivered, int Failed);

/// <summary>Delivers the notices that are due. One that is not taken is tried again later, a little longer each
/// time, and given up after <see cref="Notice.Wait"/> runs out. A subscriber's notices go in the order they were
/// made; one slow subscriber does not hold up another.</summary>
public sealed class Delivering(INotices notices, INoticeBodies bodies, IWebhookWire wire, TimeProvider clock)
{
    public async Task<DeliveryRound> Run(int limit, CancellationToken ct)
    {
        var due = await notices.Due(limit, clock.GetUtcNow(), ct);
        var (delivered, failed) = (0, 0);
        await Task.WhenAll(due.GroupBy(n => n.Subscription).Select(async theirs =>
        {
            foreach (var notice in theirs)
            {
                if (await One(notice, ct)) Interlocked.Increment(ref delivered);
                else
                {
                    Interlocked.Increment(ref failed);
                    // The rest of this subscriber's notices wait their turn behind the one that failed.
                    break;
                }
            }
        }));
        return new(delivered, failed);
    }

    private async Task<bool> One(NoticeDue notice, CancellationToken ct)
    {
        string? failure;
        if (await bodies.Of(notice, ct) is not { } body) failure = "communication_gone";
        else
        {
            try { failure = await wire.Post(notice.Url, WebhookSignature.Headers(notice.Secret, notice.Id, clock.GetUtcNow(), body), body, ct); }
            catch (HttpRequestException) { failure = "not_reached"; }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { failure = "timed_out"; }
        }
        if (failure is null) { await notices.Delivered(notice.Id, clock.GetUtcNow(), ct); return true; }

        var attempts = notice.Attempts + 1;
        var wait = failure == "communication_gone" ? null : Notice.Wait(attempts);
        await notices.Failed(notice.Id, attempts, wait is null ? null : clock.GetUtcNow() + wait, failure, ct);
        return false;
    }
}
