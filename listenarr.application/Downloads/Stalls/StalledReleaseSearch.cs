namespace Listenarr.Application.Downloads.Stalls;

/// <summary>
/// Holds only raw indexer results between polls. The monitor owns one search per client.
/// Scoring, ownership checks and changes to Deluge always run on a fresh successful poll.
/// </summary>
public sealed class StalledReleaseSearch(
    string downloadId,
    Func<string, SearchRequest, Task<List<IndexerSearchResult>>> search,
    TimeProvider clock) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private DateTimeOffset _started = clock.GetUtcNow();
    private Task<List<IndexerSearchResult>>? _lookup;

    internal ReplacementSearchSummary Summary { get; } = new();
    public string DownloadId => downloadId;
    public bool Expired => clock.GetUtcNow() - _started >= TimeSpan.FromMinutes(5);
    private bool _usenet;
    internal string? CurrentQuery { get; private set; }

    internal Task<List<IndexerSearchResult>> GetOrStart(string query, CancellationToken stoppingToken)
    {
        if (_lookup != null && CurrentQuery == query && _usenet == Summary.UsenetOnly)
        {
            return _lookup;
        }

        CurrentQuery = query;
        _usenet = Summary.UsenetOnly;
        _started = clock.GetUtcNow();
        _lookup = RunAsync(query, stoppingToken);
        // A resumed transfer may discard this search before the next poll observes a failure.
        _ = _lookup.ContinueWith(failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return _lookup;
    }

    private async Task<List<IndexerSearchResult>> RunAsync(string query, CancellationToken stoppingToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _stop.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(65));
        var results = await search(query, Summary.CreateRequest(budget.Token));
        budget.Token.ThrowIfCancellationRequested();
        return results;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
