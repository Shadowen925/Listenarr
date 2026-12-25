namespace Listenarr.Application.Search.Indexers.Common;

public sealed class IndexerUnavailableException() : Exception("Search unavailable. Check search health under Settings > Indexers.");

public sealed record IndexerHealthSnapshot(
    int IndexerId, int ConsecutiveFailures, DateTimeOffset? RetryAt,
    DateTimeOffset? LastSuccessAt, DateTimeOffset? LastFailureAt,
    string? LastFailure, long LastDurationMs, int? LastResultCount);

/// <summary>Shared across search scopes. Only the next real search probes a paused indexer.</summary>
public sealed class IndexerSearchHealth(TimeProvider clock)
{
    private readonly object _gate = new();
    private readonly Dictionary<int, IndexerHealthSnapshot> _entries = [];
    private readonly HashSet<int> _probing = [];

    public IndexerHealthSnapshot[] Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries.Values];
        }
    }

    public void Reset(int id)
    {
        lock (_gate)
        {
            _entries.Remove(id);
            _probing.Remove(id);
        }
    }

    internal bool TryStart(int id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.RetryAt == null)
            {
                return true;
            }

            return entry.RetryAt <= clock.GetUtcNow() && _probing.Add(id);
        }
    }

    internal void Cancel(int id)
    {
        lock (_gate)
        {
            _probing.Remove(id);
        }
    }

    internal void Record(int id, long elapsedMs, int? count, string? failure)
    {
        if (id <= 0)
        {
            return;
        }

        lock (_gate)
        {
            _probing.Remove(id);
            var now = clock.GetUtcNow();
            _entries.TryGetValue(id, out var previous);
            var failures = failure == null ? 0 : (previous?.ConsecutiveFailures ?? 0) + 1;
            var minutes = failures switch { < 2 => 0, 2 => 5, 3 => 10, 4 => 20, _ => 30 };
            _entries[id] = new(id, failures, minutes == 0 ? null : now.AddMinutes(minutes),
                failure == null ? now : previous?.LastSuccessAt,
                failure == null ? previous?.LastFailureAt : now,
                failure ?? previous?.LastFailure, elapsedMs, count);
        }
    }
}
