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
using Microsoft.Extensions.DependencyInjection;

namespace Listenarr.Infrastructure.Downloads.Processing
{
    public partial class DownloadProcessingJobProcessor
    {
        private async Task ProcessReadyQueueAsync(CancellationToken cancellationToken)
        {
            using var scope = scopeFactory.CreateScope();
            var downloadProcessingJobService = scope.ServiceProvider.GetRequiredService<IDownloadProcessingJobService>();
            var downloadRepository = scope.ServiceProvider.GetRequiredService<IDownloadRepository>();
            var downloadService = scope.ServiceProvider.GetRequiredService<IDownloadService>();

            var job = await downloadProcessingJobService.GetNextJobAsync();
            if (job == null)
            {
                return;
            }

            using var logScope = logger.BeginScope(new Dictionary<string, object?>
            {
                ["JobId"] = job.Id,
                ["DownloadId"] = job.DownloadId,
                ["CorrelationId"] = job.GetOrCreateCorrelationId()
            });
            try
            {
                await ProcessJobAsync(job, cancellationToken);
            }
            catch (DownloadProcessingException exception)
            {
                logger.LogError($"Job {job.Id} failed: {exception.Message}");
                await downloadProcessingJobService.UpdateJobAsync(job.MarkAsFailed(exception.Message));
            }

            if (job.Status == ProcessingJobStatus.Failed)
            {
                // Unable to process import job and retries exceeded
                var download = await downloadRepository.GetByIdAsync(job.DownloadId);
                if (download == null)
                {
                    logger.LogError($"Download {job.DownloadId} disappeared after job {job.Id} failed");
                    return;
                }

                download.Blocked(
                    "Unable to import the download",
                    $"See the log of job {job.Id} for more information");
                if (job.HasCheckpoint("NeedsAttention")
                    || !string.IsNullOrWhiteSpace(
                        download.GetMetadataString(Download.RecoveredSourceFilesMetadataKey)))
                {
                    download.SetMetadata(
                        "Recovery.State",
                        job.HasCheckpoint("NeedsAttention")
                            ? "NeedsAttention"
                            : "ImportFailed");
                    download.SetMetadata(
                        "Recovery.Reason",
                        job.ErrorMessage
                            ?? "Import failed after the configured processing retries were exhausted.");
                }

                await downloadService.UpdateAsync(download);
            }
        }
    }
}
