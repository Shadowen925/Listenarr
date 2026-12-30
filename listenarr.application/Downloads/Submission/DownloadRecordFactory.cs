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

namespace Listenarr.Application.Downloads.Submission
{
    internal static class DownloadRecordFactory
    {
        public static Download CreateQueuedDownload(
            string downloadId,
            TrustedDownloadCandidate candidate,
            PreparedDownloadSubmission submission,
            DownloadClientConfiguration downloadClient,
            string downloadClientId,
            int? audiobookId)
        {
            var metadata = new Dictionary<string, object>
            {
                ["Source"] = candidate.Source,
                ["Seeders"] = candidate.Seeders ?? 0,
                ["Quality"] = candidate.Quality ?? string.Empty,
                ["Language"] = candidate.Language ?? string.Empty,
                ["DownloadType"] = submission.Protocol.ToString()
            };

            if (candidate.ReplacementVersion is { } version)
                metadata["ReplacementVersion"] = version;

            if (!string.IsNullOrWhiteSpace(candidate.SelectionReason))
            {
                metadata["SelectionReason"] = candidate.SelectionReason;
            }

            if (!string.IsNullOrWhiteSpace(candidate.Id))
            {
                metadata["ReleaseId"] = candidate.Id;
            }

            if (submission is PreparedTorrentSubmission torrent && !string.IsNullOrWhiteSpace(torrent.InfoHash))
            {
                metadata["TorrentHash"] = torrent.InfoHash;
            }

            return new Download
            {
                Id = downloadId,
                AudiobookId = audiobookId,
                Title = candidate.Title,
                Artist = candidate.Artist,
                Album = candidate.Album,
                Language = candidate.Language,
                OriginalUrl = submission.OriginalLocator,
                Progress = 0,
                TotalSize = candidate.Size,
                DownloadedSize = 0,
                DownloadPath = downloadClient.DownloadPath ?? string.Empty,
                FinalPath = string.Empty,
                StartedAt = DateTime.UtcNow,
                DownloadClientId = downloadClientId,
                Metadata = metadata
            };
        }
    }
}
