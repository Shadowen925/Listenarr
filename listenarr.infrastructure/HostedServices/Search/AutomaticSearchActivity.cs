using Microsoft.Extensions.Logging;

namespace Listenarr.Infrastructure.HostedServices.Search;

// A full snapshot repairs missed transitions when a tab reconnects mid-search.
public sealed class AutomaticSearchActivity(IHubContext<DownloadHub> hub, ILogger<AutomaticSearchActivity> logger) : IAutomaticSearchActivity
{
    private readonly Dictionary<int, int> _counts = new();
    private long _revision;

    public sealed record Snapshot(long Revision, int[] AudiobookIds, int? QueuedId);

    public int[] ActiveIds()
    {
        lock (_counts) return _counts.Keys.ToArray();
    }

    public Task SendCurrentAsync(IClientProxy caller)
    {
        Snapshot snapshot;
        lock (_counts)
            snapshot = new(_revision, _counts.Keys.ToArray(), null);
        return PublishAsync(caller, snapshot);
    }

    public async Task<Search> StartAsync(int id)
    {
        Snapshot snapshot;
        lock (_counts)
        {
            _counts[id] = _counts.GetValueOrDefault(id) + 1;
            snapshot = new(++_revision, _counts.Keys.ToArray(), null);
        }
        await PublishAsync(hub.Clients.All, snapshot);
        return new Search(this, id);
    }

    private Task FinishAsync(int id, bool queued)
    {
        Snapshot snapshot;
        lock (_counts)
        {
            if (--_counts[id] == 0) _counts.Remove(id);
            snapshot = new(++_revision, _counts.Keys.ToArray(), queued ? id : null);
        }
        return PublishAsync(hub.Clients.All, snapshot);
    }

    private async Task PublishAsync(IClientProxy client, Snapshot snapshot)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.SendAsync("AutomaticSearchActivity", snapshot, timeout.Token);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            logger.LogWarning(ex, "Unable to broadcast automatic search activity");
        }
    }

    public sealed class Search(AutomaticSearchActivity owner, int id) : IAsyncDisposable
    {
        private int _finished;
        public bool Queued { get; set; }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _finished, 1) == 0
            ? new ValueTask(owner.FinishAsync(id, Queued))
            : ValueTask.CompletedTask;
    }
}
