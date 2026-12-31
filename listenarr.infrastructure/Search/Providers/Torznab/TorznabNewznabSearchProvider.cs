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

namespace Listenarr.Infrastructure.Search.Providers.Torznab;

/// <summary>
/// Search provider for Torznab and Newznab compatible indexers.
/// Supports both torrent and usenet indexers using the standard Torznab/Newznab XML API.
/// </summary>
public partial class TorznabNewznabSearchProvider : IIndexerSearchProvider
{
    private readonly TorznabRequests _requests;
    internal TimeSpan BackupTimeout { get; init; } = TimeSpan.FromSeconds(20);
    private readonly AudioBookBayDirect? _direct;
    private readonly HttpClient _httpClient;
    private readonly ILogger<TorznabNewznabSearchProvider> _logger;

    public string IndexerType => "Torznab"; // Handles both Torznab and Newznab

    public TorznabNewznabSearchProvider(
        HttpClient httpClient,
        ILogger<TorznabNewznabSearchProvider> logger,
        TorznabRequests? requests = null,
        AudioBookBayDirect? direct = null)
    {
        _direct = direct;
        _requests = requests ?? new TorznabRequests();
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<List<IndexerSearchResult>> SearchAsync(
        Indexer indexer,
        string query,
        string? category = null,
        SearchRequest? request = null)
    {
        try
        {
            // Build Torznab/Newznab API URL (redact api keys before logging)
            var url = TorznabNewznabRequestBuilder.BuildUrl(indexer, query, category);
            var redactedUrl = LogRedaction.RedactText(url, LogRedaction.GetSensitiveValuesFromEnvironment().Concat(new[] { indexer.ApiKey ?? string.Empty }));
            _logger.LogDebug("Indexer API URL: {Url}", redactedUrl);

            var token = request?.IndexerToken ?? CancellationToken.None;
            var directFirst = AudioBookBayDirect.Enabled(indexer);
            var routes = directFirst ? _direct : null;
            if (routes != null && await routes.TrySearchAsync(indexer, query, token) is { } listings)
            {
                return listings;
            }
            token.ThrowIfCancellationRequested();
            routes?.CheckBackup(indexer.Id);
            using var backup = directFirst
                ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            backup?.CancelAfter(BackupTimeout);
            var fetchToken = backup?.Token ?? token;
            string xmlContent;
            try
            {
                xmlContent = await _requests.FetchAsync(url, () => FetchAsync(url, indexer, fetchToken), fetchToken);
            }
            catch (HttpRequestException ex) when (routes != null && !token.IsCancellationRequested
                && (ex is IndexerRateLimitException || ex.StatusCode == null || (int)ex.StatusCode >= 500))
            {
                throw routes.BackupFailed(indexer.Id, ex);
            }
            catch (OperationCanceledException ex) when (backup?.IsCancellationRequested == true && !token.IsCancellationRequested)
            {
                if (routes != null)
                    throw routes.BackupFailed(indexer.Id, ex);
                throw new TimeoutException("AudioBook Bay backup timed out.");
            }

            // Parse Torznab/Newznab XML response
            var results = await ParseTorznabResponseAsync(xmlContent, indexer, token);
            routes?.BackupSucceeded(indexer.Id);

            _logger.LogInformation("Indexer {Name} returned {Count} results", indexer.Name, results.Count);
            return results;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException && ex is not StackOverflowException)
        {
            _logger.LogError(
                "Error searching Torznab/Newznab indexer {Name} ({FailureType})",
                indexer.Name,
                ex.GetType().Name);
            throw;
        }
    }

    private async Task<string> FetchAsync(string url, Indexer indexer, CancellationToken token)
    {
        // Make HTTP request with User-Agent header
        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, url);
        var version = typeof(TorznabNewznabSearchProvider).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        var userAgent = $"Listenarr/{version} (+https://github.com/Listenarrs/listenarr)";
        requestMessage.Headers.UserAgent.ParseAdd(userAgent);

        using var response = await _httpClient.SendAsync(requestMessage, token);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Indexer {Name} returned status {Status}", indexer.Name, response.StatusCode);
            if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - (response.Headers.Date ?? DateTimeOffset.UtcNow));
                // Pause even the first rejected request, without allowing an invalid date to disable the feed indefinitely.
                throw new IndexerRateLimitException(delay is { } wait && wait > TimeSpan.Zero
                    ? TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds, 86400))
                    : TimeSpan.FromMinutes(5));
            }
            throw new HttpRequestException(
                $"Indexer returned HTTP {(int)response.StatusCode}.",
                null,
                response.StatusCode);
        }

        return await response.Content.ReadAsStringAsync(token);
    }

    private string BuildTorznabUrl(Indexer indexer, string query, string? category)
    {
        return TorznabNewznabRequestBuilder.BuildUrl(indexer, query, category);
    }

}
