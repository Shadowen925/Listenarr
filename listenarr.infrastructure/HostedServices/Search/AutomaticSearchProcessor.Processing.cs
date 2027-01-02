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
using Listenarr.Application.Downloads.Stalls;
using Listenarr.Application.Search.Matching;

namespace Listenarr.Infrastructure.HostedServices.Search
{
    public partial class AutomaticSearchProcessor
    {
        private async Task<int> ProcessAudiobookAsync(
            Audiobook audiobook,
            ISearchService searchService,
            IQualityProfileService qualityProfileService,
            IDownloadService downloadService,
            IAudiobookRepository audiobookRepository,
            IDownloadRepository downloadRepository,
            IAudiobookFileRepository fileRepository,
            IAudiobookScanService audiobookScanService,
            IReleaseRejectionRepository releaseRejections,
            IQuickAddOperationRepository quickAddOperations,
            IConfigurationService configurationService,
            IReadOnlyList<string> indexersQueried,
            AutomaticSearchTrigger searchTrigger,
            int retryIntervalHours,
            CancellationToken stoppingToken)
        {
            var (quickAddOperation, allDownloads, shouldSkip) = await GetSearchContextAsync(
                audiobook,
                downloadRepository,
                quickAddOperations,
                searchTrigger,
                stoppingToken);
            if (shouldSkip) return 0;

            if (await FailIfQualityProfileMissingAsync(
                audiobook,
                quickAddOperation,
                quickAddOperations,
                stoppingToken))
            {
                return 0;
            }

            // Check existing quality and decide whether to search
            var (cutoffMet, bestExistingQuality) = await _qualityEvaluator.GetExistingQualityAsync(audiobook, downloadRepository, fileRepository, stoppingToken);
            _logger.LogInformation("Audiobook '{Title}': cutoff met={CutoffMet}, best existing quality={BestQuality}",
                audiobook.Title, cutoffMet, bestExistingQuality ?? "none");

            cutoffMet = await VerifyBlankCutoffHasRegisteredFileAsync(
                audiobook, quickAddOperation, cutoffMet,
                fileRepository, audiobookScanService, stoppingToken);

            if (await TryResolveVerifiedNoMatchAsync(
                audiobook,
                quickAddOperation,
                quickAddOperations,
                fileRepository,
                audiobookScanService,
                stoppingToken))
            {
                return 0;
            }

            // Skip automatic search if quality cutoff is already met
            if (ShouldSkipForExistingQuality(audiobook, quickAddOperation, cutoffMet))
            {
                return 0;
            }

            if (!await TryReopenNoMatchAsync(quickAddOperation, quickAddOperations, stoppingToken))
            {
                return 0;
            }

            await using var activity = _activity == null ? null : await _activity.StartAsync(audiobook.Id);
            // Build search query
            var searchQueries = _resultClassifier.BuildSearchQueries(audiobook);
            var searchQuery = searchQueries.FirstOrDefault() ?? string.Empty;
            _logger.LogInformation("Searching for audiobook '{Title}' with query: {Query}", audiobook.Title, searchQuery);
            if (quickAddOperation != null)
            {
                await quickAddOperations.AdvanceAsync(
                    audiobook.Id,
                    QuickAddOperationState.Searching,
                    cancellationToken: stoppingToken);
            }

            var submissionAttempts = new List<AutomaticSearchSubmissionAttempt>();
            var rejectionReasons = new List<string>();
            var rawSearchResults = new List<SearchResult>();
            var searchResults = new List<SearchResult>();
            var attemptedQueries = new List<string>();
            var successfulQueries = 0;
            var totalIndexerResultCount = 0;
            var identityRejectedCount = 0;
            var identityMatchCount = 0;
            var qualityRejectedCount = 0;
            var indexerOutcomes = new List<AutomaticSearchIndexerOutcome>();
            List<QualityScore> scoredResults;
            Dictionary<SearchResult, AutomaticSearchIndexerOutcome> origins;
            var rejectedReleases = await ReleaseRejectionSet.LoadAsync(releaseRejections, audiobook.Id, stoppingToken);

            // Never re-grab a release that failed or was already grabbed (like Sonarr's history check).
            foreach (var priorDownload in allDownloads.Where(download =>
                download.Status is not (DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Paused)))
                rejectedReleases.AddDownload(priorDownload);

            Exception? lastSearchException = null;
            try
            {
                var collected = await CollectSearchResultsAsync(searchService, searchQueries, audiobook.Id, audiobook, rejectedReleases, qualityProfileService);
                rawSearchResults = collected.Results;
                origins = collected.Origins;
                scoredResults = collected.Scores;
                attemptedQueries = collected.QueriesAttempted;
                successfulQueries = collected.SuccessfulQueryCount;
                totalIndexerResultCount = collected.RawResultCount;
                indexerOutcomes = collected.IndexerOutcomes;
                lastSearchException = collected.LastFailure;
                if (successfulQueries == 0 && lastSearchException != null)
                {
                    throw new InvalidOperationException(
                        "All automatic search query variants failed.");
                }

                if (lastSearchException != null)
                {
                    rejectionReasons.Add("SomeSearchQueriesFailed");
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested
                && ex is not (OutOfMemoryException or StackOverflowException))
            {
                audiobook.LastSearchTime = DateTime.UtcNow;
                await audiobookRepository.UpdateAsync(audiobook);
                await PublishDiagnosticAsync(
                    audiobook,
                    string.Join(" | ", attemptedQueries),
                    "IndexerFailure",
                    resultCount: 0,
                    eligibleCount: 0,
                    rejectedCount: 0,
                    searchTrigger,
                    indexersQueried,
                    nextRetryAt: DateTime.UtcNow.AddHours(retryIntervalHours),
                    queriesAttempted: attemptedQueries,
                    indexerOutcomes: indexerOutcomes);
                if (quickAddOperation != null)
                {
                    await quickAddOperations.AdvanceAsync(
                        audiobook.Id,
                        QuickAddOperationState.FailedNeedsAttention,
                        failureReason: "Automatic search failed before indexer results were available.",
                        cancellationToken: stoppingToken);
                }
                throw;
            }
            var searchedQuery = string.Join(" | ", attemptedQueries);
            if (quickAddOperation != null)
            {
                await quickAddOperations.AdvanceAsync(
                    audiobook.Id,
                    QuickAddOperationState.EvaluatingReleases,
                    cancellationToken: stoppingToken);
            }
            // Limit examples across the entire check, including very broad one-word searches.
            var examples = 0;
            void RecordRejection(SearchResult result, IReadOnlyList<string> reasons)
            {
                if (examples >= 30 || !origins.TryGetValue(result, out var entry)) return;
                (entry.RejectedReleases ??= []).Add(new AutomaticSearchRejection(
                    SanitizeDiagnosticText(result.Title), reasons.Take(4).Select(SanitizeDiagnosticText).ToArray()));
                examples++;
            }

            (searchResults, identityRejectedCount) = FilterIdentityMatchedResults(audiobook, rawSearchResults,
                (result, conflicts) =>
                {
                    if (examples < 15) RecordRejection(result, conflicts);
                    foreach (var reason in conflicts)
                        if (!rejectionReasons.Contains(reason)) rejectionReasons.Add(reason);
                });
            identityMatchCount = searchResults.Count;

            _logger.LogInformation(
                "Found {Count} matching search results for audiobook '{Title}' using query '{Query}'",
                searchResults.Count,
                audiobook.Title,
                searchedQuery);

            await BroadcastRawSearchProgressAsync(
                audiobook,
                searchedQuery,
                totalIndexerResultCount,
                rawSearchResults,
                identityRejectedCount);

            if (!searchResults.Any())
            {
                if (identityRejectedCount > 0)
                {
                    rejectionReasons.Add("IdentityMismatch");
                }

                if (lastSearchException != null)
                {
                    _logger.LogWarning(
                        lastSearchException,
                        "Automatic search found no results and at least one query failed for audiobook {AudiobookId}",
                        audiobook.Id);
                }
                _logger.LogInformation("No search results found for audiobook '{Title}'", audiobook.Title);
                await PublishDiagnosticAsync(
                    audiobook,
                    searchedQuery,
                    identityRejectedCount > 0
                        ? "NoSuitableReleases"
                        : lastSearchException == null ? "NoReleases" : "PartialIndexerFailure",
                    resultCount: totalIndexerResultCount,
                    eligibleCount: 0,
                    rejectedCount: identityRejectedCount,
                    searchTrigger,
                    indexersQueried,
                    rejectionReasons: rejectionReasons,
                    nextRetryAt: DateTime.UtcNow.AddHours(retryIntervalHours),
                    queriesAttempted: attemptedQueries,
                    indexerOutcomes: indexerOutcomes,
                    distinctCandidateCount: rawSearchResults.Count,
                    identityMatchCount: identityMatchCount,
                    qualityRejectedCount: qualityRejectedCount);
                if (quickAddOperation != null)
                {
                    await quickAddOperations.AdvanceAsync(
                        audiobook.Id,
                        QuickAddOperationState.NoMatchingReleases,
                        failureReason: "No matching releases were found.",
                        cancellationToken: stoppingToken);
                }
                return 0;
            }

            qualityRejectedCount = scoredResults.Count(result => result.IsRejected);
            var releaseRejectionCount = scoredResults.RemoveAll(score =>
            {
                if (!rejectedReleases.Matches(score.SearchResult)) return false;
                RecordRejection(score.SearchResult, ["PreviouslyRejected"]);
                return true;
            });
            foreach (var score in scoredResults.Where(score => score.IsRejected))
                RecordRejection(score.SearchResult, score.RejectionReasons);
            rejectionReasons.AddRange(scoredResults
                .Where(result => result.IsRejected)
                .SelectMany(result => result.RejectionReasons)
                .Where(reason => !string.IsNullOrWhiteSpace(reason)));
            if (releaseRejectionCount > 0)
            {
                rejectionReasons.Add("PreviouslyRejected");
            }

            // Log all scored results for debugging
            _logger.LogInformation("Scored {Count} search results for audiobook '{Title}':", scoredResults.Count, audiobook.Title);

            await BroadcastScoredSearchProgressAsync(
                audiobook,
                searchedQuery,
                totalIndexerResultCount,
                identityRejectedCount,
                searchResults.Count,
                releaseRejectionCount,
                scoredResults);

            var eligibleResults = await AudiobookSearchResultMatcher.RankAutomaticAsync(audiobook, scoredResults, downloadRepository);
            if (!string.IsNullOrWhiteSpace(bestExistingQuality))
            {
                var removed = eligibleResults.RemoveAll(result =>
                {
                    if (_qualityEvaluator.IsQualityBetter(result.SearchResult.Quality, bestExistingQuality, audiobook.QualityProfile!))
                        return false;
                    RecordRejection(result.SearchResult, ["NoReleaseImprovesExistingQuality"]);
                    return true;
                });
                if (removed > 0 && eligibleResults.Count == 0)
                    rejectionReasons.Add("NoReleaseImprovesExistingQuality");
            }

            if (eligibleResults.Count == 0)
            {
                _logger.LogInformation(
                    "No eligible release remains for audiobook '{Title}'",
                    audiobook.Title);
                await PublishDiagnosticAsync(
                    audiobook,
                    searchedQuery,
                    "NoSuitableReleases",
                    totalIndexerResultCount,
                    eligibleCount: 0,
                    rejectedCount: scoredResults.Count(s => s.IsRejected) + releaseRejectionCount,
                    searchTrigger,
                    indexersQueried,
                    rejectionReasons: rejectionReasons.Distinct(StringComparer.Ordinal).Take(100).ToArray(),
                    nextRetryAt: DateTime.UtcNow.AddHours(retryIntervalHours),
                    queriesAttempted: attemptedQueries,
                    indexerOutcomes: indexerOutcomes,
                    distinctCandidateCount: rawSearchResults.Count,
                    identityMatchCount: identityMatchCount,
                    qualityRejectedCount: qualityRejectedCount);
                if (quickAddOperation != null)
                {
                    await quickAddOperations.AdvanceAsync(
                        audiobook.Id,
                        QuickAddOperationState.NoMatchingReleases,
                        failureReason: "No acceptable release matched the audiobook.",
                        cancellationToken: stoppingToken);
                }
                return 0;
            }

            foreach (var scoredResult in eligibleResults)
            {
                stoppingToken.ThrowIfCancellationRequested();
                var result = scoredResult.SearchResult;
                result.Score = scoredResult.TotalScore;
                var isTorrent = _resultClassifier.IsTorrentResult(result);
                string? clientType = null;
                try
                {
                    if (quickAddOperation != null)
                    {
                        await quickAddOperations.AdvanceAsync(
                            audiobook.Id,
                            QuickAddOperationState.DownloadSubmissionPending,
                            selectedRelease: result.Title,
                            cancellationToken: stoppingToken);
                    }
                    var clientId = await _downloadClientSelector.GetAppropriateDownloadClientAsync(result, isTorrent);
                    if (string.IsNullOrWhiteSpace(clientId))
                    {
                        submissionAttempts.Add(new AutomaticSearchSubmissionAttempt(
                            result.Title,
                            null,
                            "Failed",
                            "NoCompatibleClient"));
                        continue;
                    }

                    var clientConfiguration = await configurationService.GetDownloadClientConfigurationAsync(clientId);
                    clientType = clientConfiguration?.Type;
                    var downloadId = await downloadService.StartDownloadAsync(result, clientId, audiobook.Id);
                    if (string.IsNullOrWhiteSpace(downloadId))
                    {
                        submissionAttempts.Add(new AutomaticSearchSubmissionAttempt(
                            result.Title,
                            clientType,
                            "Skipped",
                            "DuplicatePrevented"));
                        await PublishDiagnosticAsync(
                            audiobook,
                            searchedQuery,
                            "DuplicatePrevented",
                            totalIndexerResultCount,
                            eligibleCount: eligibleResults.Count,
                            rejectedCount: scoredResults.Count(s => s.IsRejected) + releaseRejectionCount,
                            searchTrigger,
                            indexersQueried,
                            selectedRelease: result.Title,
                            rejectionReasons: rejectionReasons.Distinct(StringComparer.Ordinal).Take(100).ToArray(),
                            submissionAttempts: submissionAttempts,
                            downloadClient: clientType,
                            nextRetryAt: DateTime.UtcNow.AddHours(retryIntervalHours),
                            queriesAttempted: attemptedQueries,
                            indexerOutcomes: indexerOutcomes,
                            distinctCandidateCount: rawSearchResults.Count,
                            identityMatchCount: identityMatchCount,
                            qualityRejectedCount: qualityRejectedCount);
                        return 0;
                    }

                    if (activity != null) activity.Queued = true;
                    if (quickAddOperation != null)
                    {
                        var submittedDownload = await downloadRepository.GetByIdAsync(downloadId);
                        if (submittedDownload != null)
                        {
                            submittedDownload.QuickAddOperationId = quickAddOperation.Id;
                            await downloadRepository.UpdateAsync(submittedDownload);
                        }
                        await quickAddOperations.AdvanceAsync(
                            audiobook.Id,
                            QuickAddOperationState.Queued,
                            selectedRelease: result.Title,
                            downloadClientId: clientId,
                            downloadId: downloadId,
                            cancellationToken: stoppingToken);
                    }
                    submissionAttempts.Add(new AutomaticSearchSubmissionAttempt(
                        result.Title,
                        clientType,
                        "Submitted",
                        null));
                    _logger.LogInformation(
                        "Queued download for audiobook '{Title}': {ResultTitle} (Score: {Score})",
                        audiobook.Title,
                        result.Title,
                        scoredResult.TotalScore);
                    await PublishDiagnosticAsync(
                        audiobook,
                        searchedQuery,
                        "DownloadQueued",
                        totalIndexerResultCount,
                        eligibleCount: eligibleResults.Count,
                        rejectedCount: scoredResults.Count(s => s.IsRejected) + releaseRejectionCount,
                        searchTrigger,
                        indexersQueried,
                        selectedRelease: result.Title,
                        rejectionReasons: rejectionReasons.Distinct(StringComparer.Ordinal).Take(100).ToArray(),
                        submissionAttempts: submissionAttempts,
                        downloadClient: clientType,
                        queriesAttempted: attemptedQueries,
                        indexerOutcomes: indexerOutcomes,
                        distinctCandidateCount: rawSearchResults.Count,
                        identityMatchCount: identityMatchCount,
                        qualityRejectedCount: qualityRejectedCount);
                    return 1;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException && ex is not StackOverflowException)
                {
                    var failureKind = ex is DownloadClientSubmissionException submissionException
                        ? submissionException.FailureKind
                        : DownloadSubmissionFailureKind.ClientUnavailable;
                    var failureReason = failureKind == DownloadSubmissionFailureKind.ReleaseSpecific
                        ? "ReleaseSourceRejected"
                        : "ClientUnavailable";
                    submissionAttempts.Add(new AutomaticSearchSubmissionAttempt(
                        result.Title,
                        clientType,
                        "Failed",
                        failureReason));
                    _logger.LogWarning(
                        ex,
                        "Automatic submission attempt failed for audiobook {AudiobookId} and release {ReleaseTitle} through client type {ClientType}",
                        audiobook.Id,
                        result.Title,
                        clientType ?? "unknown");

                    if (failureKind == DownloadSubmissionFailureKind.ReleaseSpecific)
                    {
                        var releaseKey = !string.IsNullOrWhiteSpace(result.Id)
                            ? ReleaseRejection.IdKey(result.Id)
                            : ReleaseRejection.TitleKey(result.Title);
                        if (!string.IsNullOrWhiteSpace(releaseKey))
                        {
                            await releaseRejections.AddAsync(new ReleaseRejection
                            {
                                AudiobookId = audiobook.Id,
                                ReleaseKey = releaseKey,
                                ReleaseTitle = result.Title,
                                Reason = "Automatic submission rejected the release source.",
                                Source = "AutomaticSearch"
                            }, stoppingToken);
                        }
                    }
                }
            }

            _logger.LogWarning(
                "All {AttemptCount} eligible release submission attempts failed for audiobook '{Title}'",
                submissionAttempts.Count,
                audiobook.Title);
            await PublishDiagnosticAsync(
                audiobook,
                searchedQuery,
                "AllSubmissionsFailed",
                totalIndexerResultCount,
                eligibleCount: eligibleResults.Count,
                rejectedCount: scoredResults.Count(s => s.IsRejected) + releaseRejectionCount,
                searchTrigger,
                indexersQueried,
                selectedRelease: submissionAttempts.LastOrDefault()?.ReleaseTitle,
                rejectionReasons: rejectionReasons.Distinct(StringComparer.Ordinal).Take(100).ToArray(),
                submissionAttempts: submissionAttempts,
                downloadClient: submissionAttempts.LastOrDefault()?.ClientType,
                nextRetryAt: DateTime.UtcNow.AddHours(retryIntervalHours),
                queriesAttempted: attemptedQueries,
                indexerOutcomes: indexerOutcomes,
                distinctCandidateCount: rawSearchResults.Count,
                identityMatchCount: identityMatchCount,
                qualityRejectedCount: qualityRejectedCount);
            if (quickAddOperation != null)
            {
                await quickAddOperations.AdvanceAsync(
                    audiobook.Id,
                    QuickAddOperationState.FailedNeedsAttention,
                    failureReason: "All matching release submissions failed.",
                    cancellationToken: stoppingToken);
            }
            return 0;
        }
    }
}
