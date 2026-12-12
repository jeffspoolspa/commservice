namespace Application.Ingesting;

/// <summary>A history that can be asked to be read now, ahead of its round.</summary>
public enum Quick { Texts, Calls }

/// <summary>
/// Asks for a read ahead of the round, because the carrier said something happened. It holds only times: what
/// happened is read from the carrier's history, the same way the round reads it. Asks for the same history close
/// together become one read, and two reads of it are kept <see cref="Apart"/>, so a burst of texts is one read and
/// not one each.
/// </summary>
public sealed class SyncSignal(TimeProvider clock)
{
    public static readonly TimeSpan Apart = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private readonly List<(Quick What, DateTimeOffset At)> _due = [];
    private readonly Dictionary<Quick, DateTimeOffset> _ran = [];
    private TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Read <paramref name="what"/> once after each of these waits.</summary>
    public void Ask(Quick what, params TimeSpan[] after)
    {
        TaskCompletionSource heard;
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            foreach (var wait in after)
            {
                var at = now + wait;
                if (_ran.TryGetValue(what, out var ran) && at < ran + Apart) at = ran + Apart;
                if (!_due.Any(due => due.What == what && (due.At - at).Duration() < Apart)) _due.Add((what, at));
            }
            (heard, _asked) = (_asked, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        heard.TrySetResult();
    }

    /// <summary>Done when something is next asked for. Take it before <see cref="Next"/>, so no ask is missed.</summary>
    public Task Asked { get { lock (_lock) return _asked.Task; } }

    /// <summary>When the earliest read asked for is due; null when none is.</summary>
    public DateTimeOffset? Next { get { lock (_lock) return _due.Count == 0 ? null : _due.Min(due => due.At); } }

    /// <summary>The histories due a read now, each once. They are counted as read from now.</summary>
    public IReadOnlyList<Quick> Due()
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            var due = _due.Where(one => one.At <= now).Select(one => one.What).Distinct().ToList();
            _due.RemoveAll(one => one.At <= now);
            foreach (var what in due) _ran[what] = now;
            return due;
        }
    }

    /// <summary>The round read everything: nothing asked for before now is still owed.</summary>
    public void RoundRan()
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            _due.RemoveAll(one => one.At <= now);
            foreach (var what in Enum.GetValues<Quick>()) _ran[what] = now;
        }
    }
}
