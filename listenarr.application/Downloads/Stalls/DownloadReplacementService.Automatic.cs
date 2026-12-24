using System.Globalization;
using Listenarr.Application.Common;
using Listenarr.Application.Search.Matching;
using Microsoft.Extensions.Logging;

namespace Listenarr.Application.Downloads.Stalls
{
    public sealed partial class DownloadReplacementService
    {
        public async Task<ReplacementOutcome> TryAutoReplaceAsync(
            string downloadId,
            DownloadClientConfiguration client,
            StalledDownloadPolicy policy,
            CancellationToken ct = default)
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var download = await downloadRepository.FindAsync(downloadId);
            if (download == null || download.AudiobookId is not int audiobookId
                || !string.Equals(download.DownloadClientId, client.Id, StringComparison.OrdinalIgnoreCase)
                || download.Metadata.ContainsKey(StallMetadataKeys.MissingSince)
                || download.GetMetadataString(StallMetadataKeys.ReplacementState) is "Removing" or "RemovalUncertain" or "Removed"
                || (policy.IgnoreManuallyPaused && download.Status == DownloadStatus.Paused)
                || StallTracker.GetState(download) != nameof(StallVerdict.Stalled)
                || download.Status is not (DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Paused))
            {
                return new(ReplacementOutcomeKind.Skipped, "Download is no longer eligible for automatic replacement.");
            }

            if (!policy.Enabled || !policy.AutoSearchAlternatives)
            {
                return new(ReplacementOutcomeKind.NotAllowed, "Automatic replacement is disabled.");
            }

            if (StallTracker.IsUsenetClient(client))
            {
                return new(ReplacementOutcomeKind.NotAllowed, "Automatic replacement is not supported for Usenet clients.");
            }

            var attempts = StallTracker.GetReplacementAttempts(download);
            if (attempts >= policy.MaxReplacementAttempts)
            {
                return new(ReplacementOutcomeKind.NotAllowed, $"Replacement attempt limit ({policy.MaxReplacementAttempts}) reached.");
            }

            var notBefore = StallTracker.ReadDate(download, StallMetadataKeys.NextReplacementAt);
            if (notBefore != null && now < notBefore.Value)
            {
                return new(ReplacementOutcomeKind.Skipped, "Waiting for the replacement retry delay.");
            }

            var gate = Locks.GetOrAdd(download.Id, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(0, ct))
            {
                return new(ReplacementOutcomeKind.AlreadyInProgress, "A replacement is already running for this download.");
            }

            try
            {
                var audiobook = await audiobookRepository.GetByIdAsync(audiobookId);
                if (audiobook?.QualityProfile == null)
                {
                    return await DeferAsync(download, policy, "The audiobook has no quality profile, so alternatives cannot be searched.");
                }

                TrustedDownloadCandidate? candidate;
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(25));
                    var request = new SearchRequest { StallRecoveryToken = budget.Token };
                    var excluded = await GetExcludedReleasesAsync(audiobookId, download, ct);
                    async Task<TrustedDownloadCandidate?> FindAlternativeAsync(string query)
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        var results = await searchService.SearchIndexersAsync(query, isAutomaticSearch: true, request: request);
                        budget.Token.ThrowIfCancellationRequested();
                        var eligible = results.Select(SearchResultConverters.ToSearchResult).Where(result =>
                            result.Seeders != 0
                            && TrustedDownloadCandidateFactory.ResolveProtocol(result) == DownloadProtocol.Torrent
                            && !excluded.Matches(result)
                            && AudiobookSearchResultMatcher.MatchesIdentity(audiobook, result)).ToList();
                        if (eligible.Count == 0)
                        {
                            return null;
                        }

                        var scored = await qualityProfileService.ScoreSearchResults(eligible, audiobook.QualityProfile);
                        foreach (var score in scored.Where(score => !score.IsRejected).OrderByDescending(score => score.TotalScore))
                        {
                            budget.Token.ThrowIfCancellationRequested();
                            var choice = TrustedDownloadCandidateFactory.Create(score.SearchResult);
                            try
                            {
                                if (await preparer.PrepareAsync(choice, null, budget.Token) is PreparedTorrentSubmission torrent
                                    && !string.IsNullOrWhiteSpace(torrent.InfoHash)
                                    && !excluded.MatchesHash(torrent.InfoHash))
                                {
                                    budget.Token.ThrowIfCancellationRequested();
                                    return choice with { PreparedReplacement = torrent };
                                }
                            }
                            catch (DownloadClientSubmissionException)
                            {
                                logger.LogInformation("Skipping unavailable replacement metadata for download {DownloadId}", downloadId);
                            }
                        }

                        return null;
                    }

                    var query = DownloadSearchQueryBuilder.Build(audiobook);
                    candidate = await FindAlternativeAsync(query);
                    if (candidate == null && !string.IsNullOrWhiteSpace(audiobook.Asin)
                        && !string.Equals(query, audiobook.Asin.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        candidate = await FindAlternativeAsync(audiobook.Asin.Trim());
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (OutOfMemoryException or StackOverflowException))
                {
                    logger.LogWarning("Alternative search failed for download {DownloadId} ({ErrorType})", downloadId, ex.GetType().Name);
                    return await DeferAsync(download, policy, "Alternative search failed. The original download is still tracked.");
                }

                if (candidate == null)
                {
                    return await DeferAsync(download, policy, "No eligible alternative release was found.");
                }

                // Searches can take minutes. A stale poll must never authorize removal.
                ct.ThrowIfCancellationRequested();
                var probe = download.Clone();
                probe.Metadata = new(download.Metadata);
                probe.Metadata.Remove(StallMetadataKeys.Observed);
                Download? live;
                try
                {
                    live = (await gateway.FetchDownloadsAsync(client, [probe], ct)).SingleOrDefault();
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (OutOfMemoryException or StackOverflowException))
                {
                    logger.LogWarning("Replacement recheck failed for download {DownloadId} ({ErrorType})", downloadId, ex.GetType().Name);
                    return await DeferAsync(download, policy, "Could not verify the stalled transfer. Keeping the original.");
                }

                var current = await downloadRepository.FindAsync(downloadId);
                ct.ThrowIfCancellationRequested();
                if (live == null || !live.Metadata.ContainsKey(StallMetadataKeys.Observed)
                    || live.DownloadedSize != download.DownloadedSize || live.TotalSize != download.TotalSize
                    || live.Progress != download.Progress || live.Status != download.Status
                    || current == null || current.AudiobookId != audiobookId || current.DownloadClientId != download.DownloadClientId
                    || current.GetExternalId() != download.GetExternalId() || current.Status != download.Status
                    || current.DownloadedSize != download.DownloadedSize || current.Metadata.ContainsKey(StallMetadataKeys.MissingSince)
                    || StallTracker.GetState(current) != nameof(StallVerdict.Stalled))
                {
                    return new(ReplacementOutcomeKind.Skipped, "Transfer changed during search. Waiting for the next poll.");
                }

                download = current;
                var mode = policy.CleanupBehavior switch
                {
                    StalledDownloadPolicy.CleanupNone => (DownloadRemovalMode?)null,
                    StalledDownloadPolicy.CleanupRemoveAndDelete => DownloadRemovalMode.ClientDeleteData,
                    _ => DownloadRemovalMode.ClientKeepFiles,
                };

                download.Metadata[StallMetadataKeys.ReplacementAttempts] = (attempts + 1).ToString(CultureInfo.InvariantCulture);
                download.Metadata[StallMetadataKeys.NextReplacementAt] = timeProvider.GetUtcNow().UtcDateTime.AddMinutes(Math.Max(1, policy.RetryDelayMinutes)).ToString("O", CultureInfo.InvariantCulture);

                await events.RecordAsync(DownloadEventTypes.ReplacementSelected, download, message: $"Selected '{candidate.Title}'", releaseId: candidate.Id, ct: ct);
                return await ExecuteReplacementAsync(download, candidate, mode, null, policy.AutoBlocklist, "Stalled", ct);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
