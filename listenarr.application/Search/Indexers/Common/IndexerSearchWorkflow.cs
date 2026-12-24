/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */

using Microsoft.Extensions.Logging;

namespace Listenarr.Application.Search.Indexers.Common;

public class IndexerSearchWorkflow
{
    private readonly HttpClient _httpClient;
    private readonly IConfigurationService _configurationService;
    private readonly IIndexerRepository _indexerRepository;
    private readonly IEnumerable<IIndexerSearchProvider> _searchProviders;
    private readonly IndexerAdditionalSettingsParser _additionalSettingsParser;
    private readonly TorznabResponseParser _torznabResponseParser;
    private readonly ILogger<IndexerSearchWorkflow> _logger;

    public IndexerSearchWorkflow(
        HttpClient httpClient,
        IConfigurationService configurationService,
        IIndexerRepository indexerRepository,
        IEnumerable<IIndexerSearchProvider> searchProviders,
        IndexerAdditionalSettingsParser additionalSettingsParser,
        ILogger<IndexerSearchWorkflow> logger,
        IHtmlTextExtractor? htmlTextExtractor = null)
    {
        _httpClient = httpClient;
        _configurationService = configurationService;
        _indexerRepository = indexerRepository;
        _searchProviders = searchProviders;
        _additionalSettingsParser = additionalSettingsParser;
        _logger = logger;
        _torznabResponseParser = new TorznabResponseParser(httpClient, logger, htmlTextExtractor);
    }

    public async Task<List<IndexerSearchResult>> SearchIndexersAsync(
        string query,
        string? category = null,
        SearchSortBy sortBy = SearchSortBy.Seeders,
        SearchSortDirection sortDirection = SearchSortDirection.Descending,
        bool isAutomaticSearch = false,
        SearchRequest? request = null)
    {
        var batch = await SearchIndexersWithDiagnosticsAsync(query, category, isAutomaticSearch, request);
        if (isAutomaticSearch
            && batch.IndexerOutcomes.Count > 0
            && batch.IndexerOutcomes.All(outcome => outcome.Status == "Failed"))
        {
            throw new InvalidOperationException(
                $"All {batch.IndexerOutcomes.Count} enabled indexer(s) failed while searching.");
        }

        return OrderResults(batch.Results);
    }

    public async Task<IndexerSearchBatch> SearchIndexersWithDiagnosticsAsync(
        string query,
        string? category = null,
        bool isAutomaticSearch = false,
        SearchRequest? request = null,
        IReadOnlySet<int>? excludedIndexerIds = null)
    {
        var indexers = await _indexerRepository.GetEnabledAsync(isAutomaticSearch);
        if (isAutomaticSearch && request?.StallRecoveryToken != null)
        {
            indexers = indexers.Where(indexer => string.Equals(indexer.Type, "Torrent", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (excludedIndexerIds is { Count: > 0 })
        {
            indexers = indexers.Where(indexer => !excludedIndexerIds.Contains(indexer.Id)).ToList();
        }

        _logger.LogInformation("Searching {Count} enabled indexers for query: {Query}", indexers.Count, query);

        if (!indexers.Any())
        {
            _logger.LogWarning(
                "No indexers configured for query: {Query}; automatic search will not create synthetic releases",
                query);
            return new IndexerSearchBatch(
                isAutomaticSearch ? [] : GenerateMockIndexerResults(query),
                []);
        }

        var searchTasks = indexers.Select(async indexer =>
        {
            try
            {
                _logger.LogInformation("Searching indexer {Name} ({Type}) for query: {Query}", indexer.Name, indexer.Type, query);
                var perIndexerRequest = ApplyIndexerMamOptions(indexer, request);

                var indexerResults = await SearchIndexerAsync(indexer, query, category, perIndexerRequest);
                _logger.LogInformation("Found {Count} results from indexer {Name}", indexerResults.Count, indexer.Name);
                return (
                    Results: (IReadOnlyList<IndexerSearchResult>)indexerResults,
                    Outcome: new AutomaticIndexerQueryOutcome(
                        IndexerQuerySanitizer.Sanitize(query),
                        indexer.Name ?? indexer.Implementation ?? "Indexer",
                        "Succeeded",
                        indexerResults.Count,
                        null,
                        indexer.Id));
            }
            // HttpClient wraps its own timeout in a cancellation. Keep sibling results,
            // but let ordinary cancellation propagate.
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or StackOverflowException)
                || ex is OperationCanceledException { InnerException: TimeoutException })
            {
                _logger.LogError(
                    "Error searching indexer {Name} for query {Query} ({FailureType})",
                    indexer.Name,
                    LogRedaction.SanitizeText(query),
                    ex.GetType().Name);
                return (
                    Results: (IReadOnlyList<IndexerSearchResult>)Array.Empty<IndexerSearchResult>(),
                    Outcome: new AutomaticIndexerQueryOutcome(
                        IndexerQuerySanitizer.Sanitize(query),
                        indexer.Name ?? indexer.Implementation ?? "Indexer",
                        "Failed",
                        0,
                        ex switch
                        {
                            UnsupportedIndexerProviderException => "UnsupportedIndexerImplementation",
                            OperationCanceledException or TimeoutException => "IndexerTimeout",
                            _ => ex.GetType().Name
                        },
                        indexer.Id));
            }
        }).ToList();

        var indexerResults = await Task.WhenAll(searchTasks);
        var results = indexerResults.SelectMany(result => result.Results).ToArray();
        _logger.LogInformation("Total {Count} results from all indexers for query: {Query}", results.Length, query);

        return new IndexerSearchBatch(
            results,
            indexerResults.Select(result => result.Outcome).ToArray());
    }

    public async Task<List<SearchResult>> SearchByApiAsync(string apiId, string query, string? category = null)
    {
        try
        {
            var indexer = await GetIndexerByApiIdAsync(apiId);

            if (indexer == null)
            {
                _logger.LogWarning("Indexer not found for apiId: {ApiId}", apiId);
                return new List<SearchResult>();
            }

            if (!indexer.IsEnabled)
            {
                _logger.LogWarning("Indexer {IndexerName} (apiId: {ApiId}) is not enabled", indexer.Name, apiId);
                return new List<SearchResult>();
            }

            var req = new SearchRequest();
            var mamOpts = _additionalSettingsParser.ParseMamOptions(indexer.AdditionalSettings);
            if (mamOpts != null) req.MyAnonamouse = mamOpts;

            var idxResults = await SearchIndexerAsync(indexer, query, category, req);
            return idxResults.Select(SearchResultConverters.ToSearchResult).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException && ex is not StackOverflowException)
        {
            _logger.LogError(
                "Error searching indexer {ApiId} for query {Query} ({FailureType})",
                apiId,
                LogRedaction.SanitizeText(query),
                ex.GetType().Name);
            return new List<SearchResult>();
        }
    }

    public async Task<List<IndexerSearchResult>> SearchIndexerResultsAsync(
        string apiId,
        string query,
        string? category = null,
        SearchRequest? request = null)
    {
        try
        {
            var indexer = await GetIndexerByApiIdAsync(apiId);

            if (indexer == null || !indexer.IsEnabled)
            {
                _logger.LogWarning("Indexer not found or disabled for apiId: {ApiId}", apiId);
                return new List<IndexerSearchResult>();
            }

            request = ApplyIndexerMamOptions(indexer, request);
            return await SearchIndexerAsync(indexer, query, category, request);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException && ex is not StackOverflowException)
        {
            _logger.LogError(
                "Error searching indexer {ApiId} for query {Query} ({FailureType})",
                apiId,
                LogRedaction.SanitizeText(query),
                ex.GetType().Name);
            return new List<IndexerSearchResult>();
        }
    }

    public async Task<bool> TestApiConnectionAsync(string apiId)
    {
        try
        {
            var apiConfig = await _configurationService.GetApiConfigurationAsync(apiId);
            if (apiConfig == null) return false;

            var response = await _httpClient.GetAsync(apiConfig.BaseUrl);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException && ex is not StackOverflowException)
        {
            _logger.LogError("Error testing API connection for {ApiId} ({FailureType})", apiId, ex.GetType().Name);
            return false;
        }
    }

    public async Task<List<IndexerSearchResult>> ParseTorznabResponseAsync(string xmlContent, Indexer indexer)
    {
        return await _torznabResponseParser.ParseAsync(xmlContent, indexer);
    }

    private async Task<Indexer?> GetIndexerByApiIdAsync(string apiId)
    {
        return int.TryParse(apiId, out var indexerId)
            ? await _indexerRepository.GetByIdAsync(indexerId)
            : await _indexerRepository.GetByNameAsync(apiId);
    }

    private SearchRequest? ApplyIndexerMamOptions(Indexer indexer, SearchRequest? request)
    {
        if (request?.MyAnonamouse != null)
            return request;

        var mam = _additionalSettingsParser.ParseMamOptions(indexer.AdditionalSettings);
        if (mam == null)
            return request;

        request ??= new SearchRequest();
        request.MyAnonamouse = mam;
        return request;
    }

    private async Task<List<IndexerSearchResult>> SearchIndexerAsync(
        Indexer indexer,
        string query,
        string? category = null,
        SearchRequest? request = null)
    {
        query = IndexerQuerySanitizer.Sanitize(query);
        _logger.LogInformation("Searching indexer {Name} ({Implementation}) for: {Query}", indexer.Name, indexer.Implementation, query);

        var fallbackName = GetFallbackIndexerName(indexer);
        var provider = _searchProviders.FirstOrDefault(p =>
            p.IndexerType.Equals(indexer.Implementation, StringComparison.OrdinalIgnoreCase) ||
            (p.IndexerType.Equals("Torznab", StringComparison.OrdinalIgnoreCase)
             && indexer.Implementation.Equals("Newznab", StringComparison.OrdinalIgnoreCase)));

        if (provider == null)
        {
            _logger.LogWarning("No provider found for indexer type: {Implementation}", indexer.Implementation);
            throw new UnsupportedIndexerProviderException(indexer.Implementation ?? "unknown");
        }

        var providerResults = await provider.SearchAsync(indexer, query, category, request);
        foreach (var r in providerResults.Where(r => string.IsNullOrWhiteSpace(r.Source)))
        {
            r.Source = fallbackName;
        }

        return providerResults;
    }

    private static List<IndexerSearchResult> OrderResults(IEnumerable<IndexerSearchResult> results) =>
        results.OrderByDescending(result => result.Seeders ?? 0)
            .ThenByDescending(result => result.PublishedDate)
            .ToList();

    private static string GetFallbackIndexerName(Indexer indexer)
    {
        if (!string.IsNullOrWhiteSpace(indexer.Name))
            return indexer.Name;

        if (!string.IsNullOrWhiteSpace(indexer.Implementation))
            return indexer.Implementation;

        try
        {
            var baseUrl = indexer.Url?.TrimEnd('/') ?? string.Empty;
            var baseUri = new Uri(baseUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? baseUrl : "https://" + baseUrl);
            return baseUri.Host;
        }
        catch (Exception caughtEx) when (caughtEx is not OperationCanceledException && caughtEx is not OutOfMemoryException && caughtEx is not StackOverflowException)
        {
            return "Indexer";
        }
    }

    private List<IndexerSearchResult> GenerateMockIndexerResults(string query)
    {
        return GenerateMockIndexerResults(query, "Mock Indexer", "Torrent");
    }

    private List<IndexerSearchResult> GenerateMockIndexerResults(string query, string indexerName, string indexerType)
    {
        var random = new Random();
        var results = new List<IndexerSearchResult>();
        var isUsenet = indexerType.Equals("Usenet", StringComparison.OrdinalIgnoreCase);

        _logger.LogInformation("Generating {Count} mock {Type} results for indexer {IndexerName}", 5, indexerType, indexerName);

        for (int i = 0; i < 5; i++)
        {
            var result = new IndexerSearchResult
            {
                Id = Guid.NewGuid().ToString(),
                Title = $"{query} - Quality {i + 1}",
                Artist = "Various Authors",
                Album = $"{query} Series",
                Category = "Audiobook",
                Size = random.Next(200_000_000, 1_500_000_000),
                Seeders = isUsenet ? 0 : random.Next(5, 100),
                Leechers = isUsenet ? 0 : random.Next(0, 20),
                Source = indexerName,
                PublishedDate = DateTime.UtcNow.AddDays(-random.Next(1, 365)).ToString("o"),
                Quality = i switch
                {
                    0 => "MP3 64kbps",
                    1 => "MP3 128kbps",
                    2 => "MP3 192kbps",
                    3 => "M4B 128kbps",
                    _ => "FLAC"
                },
                Format = i >= 3 ? "M4B" : "MP3",
                Language = "English"
            };

            if (isUsenet)
            {
                result.NzbUrl = $"https://{indexerName.ToLowerInvariant()}.example.com/api/nzb/{Guid.NewGuid():N}";
                result.MagnetLink = string.Empty;
                result.TorrentUrl = string.Empty;
            }
            else
            {
                result.MagnetLink = $"magnet:?xt=urn:btih:{Guid.NewGuid():N}";
                result.NzbUrl = string.Empty;
            }

            results.Add(result);
        }

        return results;
    }
}
