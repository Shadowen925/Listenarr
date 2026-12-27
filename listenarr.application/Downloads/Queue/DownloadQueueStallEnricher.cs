using Listenarr.Application.Downloads.Stalls;

namespace Listenarr.Application.Downloads.Queue
{
    /// <summary>
    /// Adds stall/replacement diagnostics from tracked Download records to the queue snapshot and surfaces
    /// tracked active downloads that the client did not report, so they can still be inspected and removed.
    /// </summary>
    internal static class DownloadQueueStallEnricher
    {
        public static void Apply(
            List<QueueItem> items,
            IEnumerable<Download> trackedDownloads,
            IReadOnlyCollection<DownloadClientConfiguration> enabledClients,
            ISet<string> clientsWithLiveQueue,
            ApplicationSettings? settings = null)
        {
            var policies = enabledClients
                .GroupBy(client => client.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => StalledDownloadPolicy.Resolve(settings, group.First()), StringComparer.OrdinalIgnoreCase);
            var byIdentity = new Dictionary<ClientDownloadItemIdentity, List<QueueItem>>();
            foreach (var item in items)
            {
                var identity = new ClientDownloadItemIdentity(item.DownloadClientId, item.Id);
                if (!byIdentity.TryGetValue(identity, out var matchingItems))
                {
                    matchingItems = new List<QueueItem>();
                    byIdentity.Add(identity, matchingItems);
                }

                matchingItems.Add(item);
            }

            var tracked = trackedDownloads.ToList();
            var conflicts = enabledClients.SelectMany(client => DelugeOwnership.ConflictingIds(client, tracked)).ToHashSet();
            foreach (var download in tracked)
            {
                if (string.Equals(download.DownloadClientId, DirectDownloadMetadataKeys.ClientId, StringComparison.OrdinalIgnoreCase)
                    || download.Status is not (DownloadStatus.Queued
                        or DownloadStatus.Downloading
                        or DownloadStatus.Paused
                        or DownloadStatus.Completed
                        or DownloadStatus.ImportPending))
                {
                    continue;
                }

                var conflict = conflicts.Contains(download.Id);
                var identity = new ClientDownloadItemIdentity(download.DownloadClientId, download.Id);
                if (byIdentity.TryGetValue(identity, out var existingItems))
                {
                    foreach (var existing in existingItems)
                    {
                        Enrich(existing, download, policies.GetValueOrDefault(download.DownloadClientId));
                        if (conflict)
                        {
                            MarkConflict(existing);
                        }
                    }

                    continue;
                }

                // Only surface a tracked download as missing once the stall tracker has confirmed the absence persisted.
                var recoveryState = download.GetMetadataString("Recovery.State");
                var isAwaitingRecoveryAction = download.Status == DownloadStatus.ImportPending
                    && !string.IsNullOrWhiteSpace(recoveryState);
                if (StallTracker.GetState(download) != nameof(StallVerdict.MissingFromClient)
                    && !isAwaitingRecoveryAction && !conflict)
                {
                    continue;
                }

                var client = enabledClients.FirstOrDefault(c => string.Equals(c.Id, download.DownloadClientId, StringComparison.OrdinalIgnoreCase));
                if (client == null || !clientsWithLiveQueue.Contains(client.Id))
                {
                    continue;
                }

                var synthetic = new QueueItem
                {
                    Id = download.Id,
                    Title = download.Title ?? "Unknown",
                    Author = download.Artist,
                    Quality = download.Metadata.TryGetValue("Quality", out var quality) ? quality?.ToString() ?? "Unknown" : "Unknown",
                    Language = download.Language,
                    Status = download.Status.ToString().ToLowerInvariant(),
                    Progress = (double)download.Progress,
                    Size = download.TotalSize,
                    Downloaded = download.DownloadedSize,
                    DownloadClient = client.Name ?? client.Id,
                    DownloadClientId = client.Id,
                    DownloadClientType = client.Type?.ToLowerInvariant() ?? "external",
                    AddedAt = download.StartedAt,
                    CanPause = false,
                    CanRemove = true,
                    AudiobookId = download.AudiobookId,
                    MissingFromClient = true,
                    RecoveryState = recoveryState,
                    RecoveryReason = download.GetMetadataString("Recovery.Reason"),
                    LocalPath = download.DownloadPath,
                    ContentPath = download.DownloadPath,
                    ErrorMessage = "The download client did not report this download.",
                };
                Enrich(synthetic, download);
                if (conflict)
                {
                    MarkConflict(synthetic);
                }

                items.Add(synthetic);
                byIdentity.Add(identity, new List<QueueItem> { synthetic });
            }
        }

        private static void MarkConflict(QueueItem item)
        {
            item.RecoveryState = "NeedsAttention";
            item.RecoveryReason = "Multiple books track this Deluge torrent. Verify which book owns it before removing any tracking entry.";
            item.ErrorMessage = item.RecoveryReason;
            item.MissingFromClient = false;
            item.StallState = null;
            item.StallReason = null;
            item.CanPause = false;
            item.CanRemove = false;
        }

        private static void Enrich(QueueItem item, Download download, StalledDownloadPolicy? policy = null)
        {
            var state = StallTracker.GetState(download);
            item.SelectionReason = download.GetMetadataString("SelectionReason");
            item.StallState = state;
            item.StallReason = download.GetMetadataString(StallMetadataKeys.Reason);
            item.StallSince = StallTracker.ReadDate(download, StallMetadataKeys.Since);
            item.LastProgressAt = StallTracker.ReadDate(download, StallMetadataKeys.LastProgressAt);
            item.ReplacementAttempts = StallTracker.GetReplacementAttempts(download);
            item.AutomaticReplacementLimit = null;
            item.NextReplacementAt = null;
            if (state == nameof(StallVerdict.Stalled) && policy != null)
            {
                item.AutomaticReplacementLimit = policy.Enabled && policy.AutoSearchAlternatives ? policy.MaxReplacementAttempts : 0;
                if (item.ReplacementAttempts < item.AutomaticReplacementLimit)
                {
                    item.NextReplacementAt = StallTracker.ReadDate(download, StallMetadataKeys.NextReplacementAt);
                }
            }

            item.ReplacementState = download.GetMetadataString(StallMetadataKeys.ReplacementState);
            item.ReplacementError = download.GetMetadataString(StallMetadataKeys.ReplacementError);
            item.MissingFromClient = item.MissingFromClient || state == nameof(StallVerdict.MissingFromClient);
            item.RecoveryState = download.GetMetadataString("Recovery.State");
            item.RecoveryReason = download.GetMetadataString("Recovery.Reason");
        }
    }
}
