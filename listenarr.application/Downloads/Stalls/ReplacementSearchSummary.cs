namespace Listenarr.Application.Downloads.Stalls;

/// <summary>Per-recovery counts only. Never put feed URLs or raw provider errors in Activity.</summary>
internal sealed class ReplacementSearchSummary
{
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _reasons = new();

    // Recheck exclusions and quality against the latest poll before using a weak fallback.
    public List<SearchResult> Fallback { get; } = [];

    public bool FirstOccurrence(SearchResult result)
    {
        var key = ReleaseRejection.IdKey(result.Id);
        return key.Length == 0 || _seen.Add(key);
    }

    public void Reject(string reason) => _reasons[reason] = _reasons.GetValueOrDefault(reason) + 1;

    private readonly HashSet<int> _unavailable = [];

    internal bool UsenetOnly { get; set; }

    internal SearchRequest CreateRequest(CancellationToken token) => new()
    {
        StallRecoveryToken = token,
        StallUsenetOnly = UsenetOnly,
        UnavailableTorrentIndexers = _unavailable
    };

    public string Describe() => (_unavailable.Count switch
    {
        0 => "",
        1 => "Partial search. 1 indexer unavailable. ",
        _ => $"Partial search. {_unavailable.Count} indexers unavailable. "
    }) + DescribeResults();

    private string DescribeResults() => _reasons.Count == 0
        ? "No alternative releases returned. Keeping the original."
        : "No eligible alternative. " + string.Join(", ", _reasons.OrderByDescending(pair => pair.Value)
            .Select(pair => $"{pair.Value} {pair.Key}")) + ". Keeping the original.";
}
