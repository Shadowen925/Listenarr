using System.Collections.Concurrent;

namespace Listenarr.Infrastructure.Search.Providers.Torznab;

/// <summary>Share only identical in-flight feed requests. Each caller parses its own results.</summary>
public sealed class TorznabRequests
{
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _pending = new(StringComparer.Ordinal);

    internal async Task<string> FetchAsync(string url, Func<Task<string>> fetch, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var mine = new Lazy<Task<string>>(fetch);
            var current = _pending.GetOrAdd(url, mine);
            try
            {
                if (current == mine)
                {
                    return await current.Value;
                }

                return await current.Value.WaitAsync(token);
            }
            catch (OperationCanceledException) when (current != mine && !token.IsCancellationRequested)
            {
                // The owner timed out or stopped. Retry under this caller's remaining budget.
                _pending.TryRemove(new(url, current));
            }
            finally
            {
                if (current == mine)
                {
                    _pending.TryRemove(new(url, mine));
                }
            }
        }
    }
}
