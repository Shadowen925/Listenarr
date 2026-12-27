/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */
using Microsoft.EntityFrameworkCore;
using Listenarr.Tests.Builders;
using Listenarr.Tests.Common;

namespace Listenarr.Tests.Features.Infrastructure.Downloads.Processing
{
    public sealed class DownloadProcessingJobCleanupProcessorTests : BaseTests
    {
        [Theory]
        [InlineData(DownloadStatus.Failed)]
        [InlineData(DownloadStatus.ImportBlocked)]
        public async Task RunCycleAsync_ArchivesOnlyVerifiedOldRecordsAndPreservesHistory(DownloadStatus status)
        {
            var root = FileService.GetTempDirectory("archive-library");
            Directory.CreateDirectory(root);
            await AddAuthorizedRootAsync(root);
            var path = Path.Combine(root, "book.m4b");
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            var book = new AudiobookBuilder().WithTitle("Archive test").Build();
            var factory = _provider.GetRequiredService<IDbContextFactory<ListenArrDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            db.AudiobookFiles.Add(new AudiobookFileBuilder().WithAudiobook(book).WithPath(path).WithSize(3).Build());
            Download Record(string id, int days) => new DownloadBuilder().WithId(id).WithAudiobookId(book.Id)
                .WithStartDate(DateTime.UtcNow.AddDays(-days)).WithStatus(status).WithTorrentHash("original").Build();
            var keep = Record("keep", 60);
            keep.SetMetadata(Download.KeepVisibleKey, true);
            db.Downloads.AddRange(Record("old", 60), Record("recent", 1), Record("busy", 60), keep);
            var job = new DownloadProcessingJobBuilder().WithPending(DateTime.UtcNow.AddDays(-60)).Build();
            job.DownloadId = "busy";
            db.DownloadProcessingJobs.Add(job);
            await db.SaveChangesAsync();

            var worker = _provider.GetRequiredService<IDownloadProcessingJobCleanupProcessor>();
            await worker.RunCycleAsync();
            var archived = await _downloadRepository.FindAsync("old");
            Assert.True(archived!.IsArchived());
            Assert.Equal(status, archived.Status);
            Assert.Equal("original", archived.GetMetadataString("TorrentHash"));
            Assert.False((await _downloadRepository.FindAsync("recent"))!.IsArchived());
            Assert.False((await _downloadRepository.FindAsync("busy"))!.IsArchived());
            Assert.False((await _downloadRepository.FindAsync("keep"))!.IsArchived());
            await worker.RunCycleAsync();
            Assert.Equal(archived.GetMetadataString(Download.ArchivedAtKey),
                (await _downloadRepository.FindAsync("old"))!.GetMetadataString(Download.ArchivedAtKey));
            Assert.Equal(3, new FileInfo(path).Length);

            await File.WriteAllBytesAsync(path, [1]);
            await worker.RunCycleAsync();
            Assert.False((await _downloadRepository.FindAsync("old"))!.IsArchived());
        }

        [Fact]
        public async Task RunCycleAsync_RemovesOldTerminalJobsAndKeepsRecentOrActiveJobs()
        {
            // Arrange
            var oldCompletedAt = DateTime.UtcNow.AddDays(-8);
            var recentCompletedAt = DateTime.UtcNow.AddDays(-1);

            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("old-completed")
                .WithCompleted(oldCompletedAt)
                .Build());
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("old-failed")
                .WithFailed(oldCompletedAt)
                .Build());
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("recent-completed")
                .WithCompleted(recentCompletedAt)
                .Build());
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("recent-failed")
                .WithFailed(recentCompletedAt)
                .Build());

            // These active jobs are intentionally older than retention. Cleanup must use terminal
            // status plus CompletedAt, not age alone, or it could delete work still in progress.
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("old-pending")
                .WithPending(oldCompletedAt)
                .Build());
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("old-processing")
                .WithProcessing(oldCompletedAt)
                .Build());
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("old-retry")
                .WithStatus(ProcessingJobStatus.Retry)
                .WithCreatedAt(oldCompletedAt)
                .Build());

            // Act
            await _provider.GetRequiredService<IDownloadProcessingJobCleanupProcessor>()
                .RunCycleAsync(CancellationToken.None);

            // Assert
            Assert.Null(await _downloadProcessingJobRepository.GetByIdAsync("old-completed"));
            Assert.Null(await _downloadProcessingJobRepository.GetByIdAsync("old-failed"));
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("recent-completed"));
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("recent-failed"));
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("old-pending"));
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("old-processing"));
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("old-retry"));
        }

        [Fact]
        public async Task RunCycleAsync_RemovesMoreThanOneCleanupBatch()
        {
            // Arrange
            var oldCompletedAt = DateTime.UtcNow.AddDays(-8);
            const int oldTerminalJobCount = 1205;

            for (var i = 0; i < oldTerminalJobCount; i++)
            {
                await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                    .WithId($"old-completed-{i}")
                    .WithCompleted(oldCompletedAt)
                    .Build());
            }

            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("recent-completed")
                .WithCompleted(DateTime.UtcNow.AddHours(-1))
                .Build());
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("old-pending")
                .WithPending(oldCompletedAt)
                .Build());
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("old-retry")
                .WithStatus(ProcessingJobStatus.Retry)
                .WithCreatedAt(oldCompletedAt)
                .Build());

            // Act
            await _provider.GetRequiredService<IDownloadProcessingJobCleanupProcessor>()
                .RunCycleAsync(CancellationToken.None);

            // Assert
            var remainingJobs = await _downloadProcessingJobRepository.GetRecentAsync(oldTerminalJobCount + 3);
            Assert.DoesNotContain(remainingJobs, job => job.Id.StartsWith("old-completed-", StringComparison.Ordinal));
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("recent-completed"));
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("old-pending"));
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("old-retry"));
        }

        [Fact]
        public async Task RunCycleAsync_WhenNoEligibleJobs_DoesNothing()
        {
            // Arrange
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("recent-completed")
                .WithCompleted(DateTime.UtcNow.AddHours(-1))
                .Build());
            await _downloadProcessingJobRepository.AddAsync(new DownloadProcessingJobBuilder()
                .WithId("active-pending")
                .WithPending(DateTime.UtcNow.AddDays(-30))
                .Build());

            // Act
            await _provider.GetRequiredService<IDownloadProcessingJobCleanupProcessor>()
                .RunCycleAsync(CancellationToken.None);

            // Assert
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("recent-completed"));
            Assert.NotNull(await _downloadProcessingJobRepository.GetByIdAsync("active-pending"));
        }
    }
}
