using Listenarr.Application.Downloads.Stalls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Listenarr.Infrastructure.Downloads.Monitoring;

public partial class DownloadMonitorProcessor
{
    private readonly Dictionary<string, StalledReleaseSearch> _stallSearches = new(StringComparer.OrdinalIgnoreCase);

    private void ClearSearch(string clientId)
    {
        if (_stallSearches.Remove(clientId, out var search))
        {
            search.Dispose();
        }
    }

    private async Task<List<IndexerSearchResult>> SearchAlternativesAsync(string query, CancellationToken ct)
    {
        // The poll's scoped services are disposed before a slow indexer can reply.
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISearchService>().SearchIndexersAsync(
            query, isAutomaticSearch: true, request: new SearchRequest { StallRecoveryToken = ct });
    }

    private async Task PollStalledSearchAsync(DownloadClientConfiguration client, StalledDownloadPolicy policy,
        List<string> stalledIds, IServiceProvider services, CancellationToken ct)
    {
        if (!policy.Enabled || !policy.AutoSearchAlternatives || stalledIds.Count == 0)
        {
            ClearSearch(client.Id);
            return;
        }

        // Finish the outstanding lookup first, even if Deluge reorders the queue.
        if (_stallSearches.TryGetValue(client.Id, out var pending))
        {
            if (stalledIds.Remove(pending.DownloadId))
            {
                stalledIds.Insert(0, pending.DownloadId);
            }
            else
            {
                ClearSearch(client.Id);
            }
        }

        var replacement = services.GetRequiredService<DownloadReplacementService>();
        foreach (var id in stalledIds)
        {
            if (!_stallSearches.TryGetValue(client.Id, out var search))
            {
                search = new StalledReleaseSearch(id, SearchAlternativesAsync, timeProvider);
                _stallSearches.Add(client.Id, search);
            }

            var outcome = await replacement.TryAutoReplaceAsync(id, client, policy, ct, search);
            if (outcome.Kind == ReplacementOutcomeKind.Searching)
            {
                return;
            }

            ClearSearch(client.Id);
            if (outcome.Kind is ReplacementOutcomeKind.Skipped or ReplacementOutcomeKind.NotAllowed or ReplacementOutcomeKind.AlreadyInProgress)
            {
                continue;
            }

            logger.LogInformation("Stalled download {DownloadId} replacement outcome: {Outcome} - {Message}",
                LogRedaction.SanitizeText(id), outcome.Kind, LogRedaction.SanitizeText(outcome.Message));
            return;
        }
    }
}
