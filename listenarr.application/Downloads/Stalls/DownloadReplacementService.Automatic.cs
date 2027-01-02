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
            CancellationToken ct = default,
            StalledReleaseSearch? pendingSearch = null)
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var download = await downloadRepository.FindAsync(downloadId);
            if ((pendingSearch != null && (pendingSearch.DownloadId != downloadId || pendingSearch.Expired))
                || download == null || download.AudiobookId is not int audiobookId
                || !string.Equals(download.DownloadClientId, client.Id, StringComparison.OrdinalIgnoreCase)
                || (download.TotalSize > 0 && download.DownloadedSize >= download.TotalSize)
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

                if (!audiobook.Monitored || audiobook.Files is { Count: > 0 })
                    return await DeferAsync(download, policy, "Automatic replacement skipped. Book is unmonitored or already has library files.");

                var summary = pendingSearch?.Summary ?? new ReplacementSearchSummary();
                string? sabId = null;
                TrustedDownloadCandidate? candidate;
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(pendingSearch == null ? 195 : 25));
                    var waiting = false;
                    var excluded = await GetExcludedReleasesAsync(audiobookId, download, ct);
                    async Task<TrustedDownloadCandidate?> FindAlternativeAsync(string query, bool hasNext)
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        var lookup = pendingSearch?.GetOrStart(query, ct)
                            ?? searchService.SearchIndexersAsync(query, isAutomaticSearch: true, request: summary.CreateRequest(budget.Token));
                        if (pendingSearch != null && !lookup.IsCompleted)
                        {
                            waiting = true;
                            return null;
                        }
                        var results = await lookup;
                        budget.Token.ThrowIfCancellationRequested();
                        if (summary.UsenetOnly)
                            return await SelectUsenetAsync(audiobook, results, excluded, summary, budget.Token);

                        var comparing = summary.Fallback.Count > 0;
                        var eligible = summary.Fallback.Where(result => !excluded.Matches(result)
                            && AudiobookSearchResultMatcher.EvaluateAutomatic(audiobook, result).IsAccepted).ToList();
                        summary.Fallback.Clear();
                        foreach (var result in results.Select(SearchResultConverters.ToSearchResult))
                        {
                            if (!summary.FirstOccurrence(result))
                            {
                                continue;
                            }

                            if (excluded.Matches(result))
                            {
                                summary.Reject("already tracked or blocked");
                            }
                            else if (result.Seeders == 0)
                            {
                                summary.Reject("without seeders");
                            }
                            else if (TrustedDownloadCandidateFactory.ResolveProtocol(result) != DownloadProtocol.Torrent)
                            {
                                summary.Reject("incompatible with torrent client");
                            }
                            else if (!AudiobookSearchResultMatcher.EvaluateAutomatic(audiobook, result).IsAccepted)
                            {
                                summary.Reject("book, author or edition mismatch");
                            }
                            else
                            {
                                eligible.Add(result);
                            }
                        }

                        if (eligible.Count == 0)
                        {
                            return null;
                        }

                        if (!comparing && hasNext && eligible.All(result => result.Seeders is null or < 3))
                        {
                            summary.Fallback.AddRange(eligible);
                            return null;
                        }

                        var scored = await qualityProfileService.ScoreSearchResults(eligible, audiobook.QualityProfile);
                        foreach (var rejected in scored.Where(score => score.IsRejected))
                        {
                            summary.Reject("rejected by quality profile");
                        }
                        foreach (var score in await AudiobookSearchResultMatcher.RankAutomaticAsync(audiobook, scored, downloadRepository))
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
                                summary.Reject("invalid or already tracked torrent");
                            }
                            catch (DownloadClientSubmissionException ex) when (ex.FailureKind == DownloadSubmissionFailureKind.ReleaseSpecific)
                            {
                                summary.Reject("with unavailable metadata");
                                logger.LogInformation("Skipping unavailable replacement metadata for download {DownloadId}", downloadId);
                            }
                        }

                        return null;
                    }

                    // Broad title fallback still goes through identity, quality and ownership checks.
                    var queries = AudiobookSearchQueryPlanner.BuildIndexerQueries(audiobook, recovery: true).ToList();
                    var start = summary.UsenetOnly ? queries.Count :
                        pendingSearch?.CurrentQuery is string currentQuery ? queries.IndexOf(currentQuery) : 0;
                    if (start < 0)
                    {
                        return new(ReplacementOutcomeKind.Skipped, "Search metadata changed. Waiting for the next poll.");
                    }

                    candidate = null;
                    for (var i = start; i < queries.Count && candidate == null && !waiting; i++)
                    {
                        candidate = await FindAlternativeAsync(queries[i], i + 1 < queries.Count);
                    }
                    if (!waiting && candidate == null && configuration != null
                        && policy.CleanupBehavior == StalledDownloadPolicy.CleanupRemove
                        && client.Type.Equals("deluge", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(audiobook.Title))
                    {
                        var targets = (await configuration.GetDownloadClientConfigurationsAsync())
                            .Where(c => c.IsEnabled && c.Type.Equals("sabnzbd", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        if (targets.Count == 1 && !string.IsNullOrWhiteSpace(targets[0].Id))
                        {
                            sabId = targets[0].Id;
                            summary.UsenetOnly = true;
                            candidate = await FindAlternativeAsync(AudiobookSearchQueryPlanner.SearchTitle(audiobook, audiobook.Title.Trim()) ?? audiobook.Title.Trim(), false);
                        }
                    }

                    if (waiting)
                    {
                        return new(ReplacementOutcomeKind.Searching, "Searching indexers for an alternative release.");
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (OutOfMemoryException or StackOverflowException))
                {
                    logger.LogWarning("Alternative search failed for download {DownloadId} ({ErrorType})", downloadId, ex.GetType().Name);
                    var reason = ex switch
                    {
                        OperationCanceledException or TimeoutException => "Alternative search timed out.",
                        InvalidOperationException => "Alternative search unavailable. Check Settings > Indexers.",
                        _ => "Alternative search failed."
                    };
                    return await DeferAsync(download, policy, reason + " The original download is still tracked.");
                }

                if (candidate == null)
                {
                    return await DeferAsync(download, policy, summary.Describe());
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
                if (mode == DownloadRemovalMode.ClientKeepFiles && client.Type.Equals("deluge", StringComparison.OrdinalIgnoreCase))
                {
                    return await SubmitBeforeRetiringAsync(download, candidate, policy, sabId ?? download.DownloadClientId, ct);
                }

                return await ExecuteReplacementAsync(download, candidate, mode, null, policy.AutoBlocklist, "Stalled", ct);
            }
            finally
            {
                gate.Release();
            }
        }

        private const string PreviousStatus = "Replacement.PreviousStatus";

        private async Task<TrustedDownloadCandidate?> SelectUsenetAsync(
            Audiobook book, List<IndexerSearchResult> hits, ReleaseRejectionSet excluded,
            ReplacementSearchSummary summary, CancellationToken ct)
        {
            var eligible = new List<SearchResult>();
            foreach (var hit in hits)
            {
                var result = SearchResultConverters.ToSearchResult(hit);
                if (!summary.FirstOccurrence(result))
                    continue;

                var evidence = AudiobookSearchResultMatcher.EvaluateAutomatic(book, result);
                if (result.Category != "3030")
                {
                    summary.Reject("outside the audiobook category");
                }
                else if (string.IsNullOrWhiteSpace(result.NzbUrl)
                    || TrustedDownloadCandidateFactory.ResolveProtocol(result) != DownloadProtocol.Usenet)
                {
                    summary.Reject("without a usable NZB link");
                }
                else if (excluded.Matches(result))
                {
                    summary.Reject("already tracked or blocked NZB");
                }
                else if (!evidence.IsAccepted || !evidence.PositiveEvidence.Contains("TitleMatch")
                    || !evidence.PositiveEvidence.Contains("AuthorMatch"))
                {
                    summary.Reject(evidence.Conflicts.Contains("ConflictingNarrator")
                        ? "with a different narrator"
                        : !evidence.PositiveEvidence.Contains("AuthorMatch")
                            ? "without a verified author match"
                            : "book or edition mismatch");
                }
                // A small NZB may only contain a sample or an abridged recording.
                else if (result.Size <= 0 || (book.Runtime is > 0 && result.Size < book.Runtime.Value * 60L * 2000))
                {
                    summary.Reject("too small for the recording");
                }
                else
                {
                    eligible.Add(result);
                }
            }

            if (eligible.Count == 0)
                return null;

            var scored = await qualityProfileService.ScoreSearchResults(eligible, book.QualityProfile!);
            foreach (var rejected in scored.Where(score => score.IsRejected))
                summary.Reject("rejected by quality profile");
            foreach (var score in await AudiobookSearchResultMatcher.RankAutomaticAsync(book, scored, downloadRepository))
            {
                ct.ThrowIfCancellationRequested();
                var choice = TrustedDownloadCandidateFactory.Create(score.SearchResult);
                try
                {
                    if (await preparer.PrepareAsync(choice, null, ct) is PreparedUsenetSubmission { NzbBytes.Length: > 0 } nzb)
                        return choice with { PreparedReplacement = nzb };
                }
                catch (DownloadClientSubmissionException ex) when (ex.FailureKind == DownloadSubmissionFailureKind.ReleaseSpecific)
                {
                    summary.Reject("with unavailable NZB metadata");
                }
            }
            return null;
        }

        private async Task<ReplacementOutcome> SubmitBeforeRetiringAsync(
            Download old, TrustedDownloadCandidate candidate, StalledDownloadPolicy policy, string targetId, CancellationToken ct)
        {
            // Release the unique active-book key while the old torrent remains in Deluge.
            // The persisted marker also covers a restart between these two writes.
            old.Metadata[PreviousStatus] = old.Status.ToString();
            old.Metadata[StallMetadataKeys.ReplacementState] = "Submitting";
            old.Metadata[StallMetadataKeys.ReplacementTarget] = candidate.Title;
            old.Status = DownloadStatus.Failed;
            await downloadRepository.UpdateAsync(old);

            string newId;
            try
            {
                newId = await downloadService.SendToDownloadClientAsync(candidate with { ReplacementVersion = old.GetMetadataString("ReplacementVersion") }, targetId, old.AudiobookId);
                if (string.IsNullOrWhiteSpace(newId))
                {
                    throw new InvalidOperationException("A concurrent download blocked replacement.");
                }
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                await RestoreAfterSubmissionFailureAsync(old);
                ct.ThrowIfCancellationRequested();
                logger.LogWarning("Deluge replacement failed for {DownloadId} ({ErrorType})", old.Id, ex.GetType().Name);
                var reason = old.GetMetadataString(StallMetadataKeys.ReplacementError)!;
                await events.RecordAsync(DownloadEventTypes.ReplacementSubmitted, old, DownloadEventOutcomes.Failure, reason, candidate.Id, ct: ct);
                return new(ReplacementOutcomeKind.SubmissionFailed, reason);
            }

            await TryTagNewDownloadAsync(newId, old);
            old.Metadata.Remove(PreviousStatus);
            old.Metadata["Replacement.NewDownloadId"] = newId;
            old.Metadata["Replacement.ReleaseId"] = candidate.Id;
            old.Metadata[StallMetadataKeys.ReplacementState] = "CleanupPending";
            old.Metadata.Remove(StallMetadataKeys.ReplacementError);
            old.Failed($"Replaced by '{candidate.Title}'");
            await downloadRepository.UpdateAsync(old);
            await events.RecordAsync(DownloadEventTypes.ReplacementSubmitted, old, message: $"Submitted '{candidate.Title}' as {newId}", releaseId: candidate.Id, ct: ct);

            var accepted = await downloadRepository.FindAsync(newId);
            if (accepted == null || accepted.Id == old.Id || accepted.AudiobookId != old.AudiobookId
                || accepted.DownloadClientId != targetId || string.IsNullOrWhiteSpace(accepted.GetExternalId())
                || accepted.Status == DownloadStatus.Failed
                || (candidate.PreparedReplacement is PreparedUsenetSubmission &&
                    (await downloadRepository.GetActiveAsync()).Any(row => row.Id != newId
                        && row.DownloadClientId == targetId && row.GetExternalId() == accepted.GetExternalId()))
                || (candidate.PreparedReplacement is PreparedTorrentSubmission torrent
                    && !string.Equals(accepted.GetExternalId(), torrent.InfoHash, StringComparison.OrdinalIgnoreCase))
                || string.Equals(accepted.GetExternalId(), old.GetExternalId(), StringComparison.OrdinalIgnoreCase))
            {
                return await ReportCleanupPendingAsync(old, newId, "Could not confirm a distinct replacement transfer.", ct);
            }

            var removal = await removalService.RemoveFromClientAsync(old, DownloadRemovalMode.ClientKeepFiles, ct);
            if (!removal.Success)
            {
                return await ReportCleanupPendingAsync(old, newId, "Deluge did not confirm removal of the original torrent.", ct);
            }

            if (policy.AutoBlocklist)
            {
                await RejectAsync(old, "Stalled", ct);
                old.Metadata[StallMetadataKeys.Blocklisted] = true;
            }

            old.Metadata[StallMetadataKeys.ReplacementState] = "Submitted";
            await downloadRepository.UpdateAsync(old);
            await events.RecordAsync(DownloadEventTypes.PreviousRemoved, old, message: "Retired original torrent and kept partial files.", ct: ct);
            return new(ReplacementOutcomeKind.Replaced, $"Replaced with '{candidate.Title}'.", true, newId);
        }

        private async Task<ReplacementOutcome> ReportCleanupPendingAsync(Download old, string newId, string reason, CancellationToken ct)
        {
            var message = $"Replacement submitted. {reason} Check Deluge before removing anything.";
            old.Metadata[StallMetadataKeys.ReplacementError] = message;
            await downloadRepository.UpdateAsync(old);
            await events.RecordAsync(DownloadEventTypes.PreviousRemoved, old, DownloadEventOutcomes.Failure, message, ct: ct);
            return new(ReplacementOutcomeKind.Replaced, message, false, newId);
        }

        private async Task RestoreAfterSubmissionFailureAsync(Download old)
        {
            var canRestore = old.AudiobookId is int bookId
                && !(await downloadRepository.GetByAudiobookIdAsync(bookId)).Any(other =>
                    other.Id != old.Id && other.Status != DownloadStatus.Failed);
            if (canRestore && Enum.TryParse<DownloadStatus>(old.GetMetadataString(PreviousStatus), out var status)
                && status is DownloadStatus.Downloading or DownloadStatus.Queued or DownloadStatus.Paused)
            {
                old.Status = status;
                old.Metadata[StallMetadataKeys.ReplacementState] = "Deferred";
                old.Metadata[StallMetadataKeys.Reason] = old.Metadata[StallMetadataKeys.ReplacementError] =
                    "Replacement submission failed. Original torrent retained.";
            }
            else
            {
                old.Metadata[StallMetadataKeys.ReplacementState] = "SubmissionUncertain";
                old.Metadata[StallMetadataKeys.ReplacementError] = "Check the existing download before retrying. Original torrent retained.";
            }

            old.Metadata.Remove(PreviousStatus);
            await downloadRepository.UpdateAsync(old);
        }
    }
}
