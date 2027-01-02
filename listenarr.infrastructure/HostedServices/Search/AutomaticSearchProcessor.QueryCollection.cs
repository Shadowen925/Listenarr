using Microsoft.Extensions.Logging;

namespace Listenarr.Infrastructure.HostedServices.Search;

public partial class AutomaticSearchProcessor
{
    private sealed record AutomaticSearchQueryCollection(
        List<SearchResult> Results,
        List<QualityScore> Scores,
        Dictionary<SearchResult, AutomaticSearchIndexerOutcome> Origins,
        List<string> QueriesAttempted,
        List<AutomaticSearchIndexerOutcome> IndexerOutcomes,
        int SuccessfulQueryCount,
        int RawResultCount,
        Exception? LastFailure);

    private async Task<AutomaticSearchQueryCollection> CollectSearchResultsAsync(
        ISearchService searchService,
        IReadOnlyList<string> searchQueries,
        int audiobookId,
        Audiobook audiobook,
        Listenarr.Application.Downloads.Stalls.ReleaseRejectionSet excluded,
        IQualityProfileService qualityProfiles)
    {
        var results = new List<SearchResult>();
        var scores = new List<QualityScore>();
        var origins = new Dictionary<SearchResult, AutomaticSearchIndexerOutcome>(ReferenceEqualityComparer.Instance);
        var queriesAttempted = new List<string>();
        var indexerOutcomes = new List<AutomaticSearchIndexerOutcome>();
        var successfulQueryCount = 0;
        var rawResultCount = 0;
        Exception? lastFailure = null;
        // A slow endpoint gets another chance on the next book, not on every spelling.
        var unavailable = new HashSet<int>();

        var checkOneMoreVariant = false;
        foreach (var query in searchQueries)
        {
            queriesAttempted.Add(query);
            List<SearchResult> queryResults;
            try
            {
                if (searchService is IAutomaticIndexerSearchService automaticSearch)
                {
                    var response = await automaticSearch.SearchAutomaticQueryAsync(query, unavailable);
                    foreach (var outcome in response.IndexerOutcomes)
                    {
                        if (outcome.FailureReason is "IndexerTimeout" or "UnsupportedIndexerImplementation" or "IndexerCoolingDown"
                            or "HTTP 401" or "HTTP 403" or "HTTP 429" or "HTTP 502" or "HTTP 503" or "HTTP 504")
                        {
                            unavailable.Add(outcome.IndexerId);
                        }
                    }
                    queryResults = response.Results.ToList();
                    foreach (var outcome in response.IndexerOutcomes)
                    {
                        var entry = new AutomaticSearchIndexerOutcome(
                            outcome.Query,
                            outcome.IndexerName,
                            outcome.Status,
                            outcome.ResultsReturned,
                            outcome.FailureReason);
                        indexerOutcomes.Add(entry);
                        foreach (var release in queryResults.Where(r => r.IndexerId.HasValue
                            ? r.IndexerId == outcome.IndexerId
                            : string.Equals(r.Source, outcome.IndexerName, StringComparison.OrdinalIgnoreCase)))
                        {
                            origins.TryAdd(release, entry);
                        }
                    }

                    if (response.IndexerOutcomes.Count == 0
                        || response.IndexerOutcomes.Any(outcome => outcome.Status != "Failed"))
                    {
                        successfulQueryCount++;
                    }

                    rawResultCount += response.IndexerOutcomes.Count > 0
                        ? response.IndexerOutcomes.Sum(outcome => outcome.ResultsReturned)
                        : queryResults.Count;
                    if (response.IndexerOutcomes.Any(outcome => outcome.Status == "Failed"))
                    {
                        lastFailure = new InvalidOperationException("One or more indexers failed for this query.");
                        if (response.IndexerOutcomes.All(outcome => unavailable.Contains(outcome.IndexerId)))
                        {
                            break;
                        }
                    }
                }
                else
                {
                    queryResults = await searchService.SearchAsync(query, isAutomaticSearch: true);
                    successfulQueryCount++;
                    rawResultCount += queryResults.Count;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is not OutOfMemoryException
                && exception is not StackOverflowException)
            {
                lastFailure = exception;
                if (checkOneMoreVariant)
                {
                    break;
                }
                _logger.LogWarning(
                    "Automatic search query failed for audiobook {AudiobookId} ({FailureType}); trying remaining query variants",
                    audiobookId,
                    exception.GetType().Name);
                continue;
            }

            var firstNew = results.Count;
            foreach (var result in queryResults)
            {
                if (!results.Any(existing => HaveSameRelease(existing, result)))
                {
                    results.Add(result);
                }
            }

            // Score each distinct identity match once, including the final spelling.
            // A release rejected by the profile cannot end the search early.
            var matches = results.Skip(firstNew)
                .Where(result => Listenarr.Application.Search.Matching.AudiobookSearchResultMatcher
                    .EvaluateAutomatic(audiobook, result).IsAccepted).ToList();
            var batch = matches.Count == 0 ? [] : await qualityProfiles.ScoreSearchResults(matches, audiobook.QualityProfile!);
            scores.AddRange(batch);
            if (checkOneMoreVariant) break;

            var candidates = batch.Where(score => !score.IsRejected).Select(score => score.SearchResult)
                .Where(result => !excluded.Matches(result)
                    && (!string.Equals(result.DownloadType, "torrent", StringComparison.OrdinalIgnoreCase)
                        || (result.Seeders ?? 0) >= (audiobook.QualityProfile?.MinimumSeeders ?? 0)))
                .ToList();
            if (candidates.Any(result => !string.Equals(result.DownloadType, "torrent", StringComparison.OrdinalIgnoreCase)
                || result.Seeders >= 3)) break;
            checkOneMoreVariant = candidates.Any(result => result.Seeders is 1 or 2);
        }

        return new AutomaticSearchQueryCollection(
            results,
            scores,
            origins,
            queriesAttempted,
            indexerOutcomes,
            successfulQueryCount,
            rawResultCount,
            lastFailure);
    }
}
