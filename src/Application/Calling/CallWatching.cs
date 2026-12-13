using Application.Abstractions;
using Domain.Communications;

namespace Application.Calling;

/// <summary>
/// Follows the calls we placed while they are going on: asks the carrier where each has got and holds that, so
/// whoever asked for the call sees it ring, connect and end without waiting for the carrier's log. It says nothing
/// of how the call went; the log does, once it is over, and that is taken by the ingestion as before.
/// </summary>
public sealed class CallWatching(ILedger ledger, ICallCarrier carrier, TimeProvider clock)
{
    /// <summary>A placed call is followed this long. One the carrier never calls over is left to the log.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromHours(4);

    /// <summary>Calls whose progress the carrier no longer keeps. They are asked about no more; the log ends them.
    /// Forgotten on a restart, when each is asked about once more.</summary>
    private readonly HashSet<Guid> _left = [];

    /// <summary>One look at every call under way. Answers with how many are still being followed after it.</summary>
    public async Task<int> Run(CancellationToken ct)
    {
        var still = 0;
        var underWay = await ledger.CallsUnderWay(clock.GetUtcNow() - Longest, ct);
        _left.IntersectWith(underWay.Select(call => call.Id));
        foreach (var call in underWay)
        {
            // Only a request the carrier took has anything to follow.
            if (call.ProviderId is not { } id || _left.Contains(call.Id)) continue;
            var seen = await carrier.Progress(id, ct);
            if (seen is { Progress: null }) { _left.Add(call.Id); continue; }
            var now = seen is null ? null : call.Progressed(seen.Progress!.Value, seen.Word);
            // A move that does not take means the log got there first: the call is settled, and no longer ours to follow.
            if (now is not null && !await ledger.Swap(call, now, ct)) continue;
            if (((now ?? call).Content as CallContent)?.Progress != CallProgress.Ended) still++;
        }
        return still;
    }
}
