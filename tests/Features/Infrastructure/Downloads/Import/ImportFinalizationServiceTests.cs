/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */
using System.Text.Json;
using Listenarr.Infrastructure.Downloads.Import;
using Microsoft.EntityFrameworkCore;
using Listenarr.Tests.Builders;
using Listenarr.Tests.Common;

namespace Listenarr.Tests.Features.Infrastructure.Downloads.Import
{
    public sealed class ImportFinalizationServiceTests : BaseTests
    {
        [Fact]
        public async Task FinalizeAsync_RequiresEveryPostImportCheckpoint()
        {
            var audiobook = await CreateAudiobook();
            var client = await CreateDownloadClientConfiguration();
            var download = await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobook(audiobook)
                .WithDownloadClientConfiguration(client)
                .WithStatus(DownloadStatus.ImportPending)
                .Build());
            var job = new DownloadProcessingJobBuilder()
                .WithDownload(download)
                .WithStatus(ProcessingJobStatus.Processing)
                .Build();
            job.SetCheckpoint("FilesImported");
            await _downloadProcessingJobRepository.AddAsync(job);

            var service = _provider.GetRequiredService<IImportFinalizationService>();

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.FinalizeAsync(
                job.Id, download.Id, audiobook.Id, audiobook.Title ?? download.Title,
                client.Id, "finalization-checkpoints", sourceRetained: null));

            Assert.Equal(DownloadStatus.ImportPending, (await _downloadRepository.GetByIdAsync(download.Id))!.Status);
            Assert.Equal(ProcessingJobStatus.Processing, (await _downloadProcessingJobRepository.GetByIdAsync(job.Id))!.Status);
        }

        [Fact]
        public async Task FinalizeAsync_CommitsDownloadJobAndHistoryIdempotently()
        {
            var audiobook = await CreateAudiobook();
            var importedOutput = await RegisterAudioOutputAsync(audiobook);
            var client = await CreateDownloadClientConfiguration();
            var download = await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobook(audiobook)
                .WithDownloadClientConfiguration(client)
                .WithStatus(DownloadStatus.ImportPending)
                .Build());
            var operation = new QuickAddOperation
            {
                RequestKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes($"finalization-operation-{audiobook.Id}"))),
                AudiobookId = audiobook.Id,
                AudiobookTitle = audiobook.Title ?? "Imported Book",
                State = QuickAddOperationState.Verifying,
                DownloadId = download.Id
            };
            download.QuickAddOperationId = operation.Id;
            await _downloadRepository.UpdateAsync(download);
            var job = new DownloadProcessingJobBuilder()
                .WithDownload(download)
                .WithStatus(ProcessingJobStatus.Processing)
                .Build();
            job.QuickAddOperationId = operation.Id;
            job.SetCheckpoint("FilesImported");
            job.SetCheckpoint("ClientMarkedImported");
            job.SetCheckpoint("ScanEnqueued", Guid.NewGuid().ToString());
            job.JobData[ImportFinalizationService.ImportedAudioOutputsJobDataKey] =
                JsonSerializer.Serialize(new[] { importedOutput });
            await using (var db = await _provider
                .GetRequiredService<IDbContextFactory<ListenArrDbContext>>()
                .CreateDbContextAsync())
            {
                db.QuickAddOperations.Add(operation);
                await db.SaveChangesAsync();
            }
            await _downloadProcessingJobRepository.AddAsync(job);

            var service = _provider.GetRequiredService<IImportFinalizationService>();
            job = (await _downloadProcessingJobRepository.GetByIdAsync(job.Id))!;
            await service.FinalizeAsync(
                job.Id, download.Id, audiobook.Id, audiobook.Title ?? download.Title,
                client.Id, "finalization-success", sourceRetained: true);
            await service.FinalizeAsync(
                job.Id, download.Id, audiobook.Id, audiobook.Title ?? download.Title,
                client.Id, "finalization-success", sourceRetained: true);

            var finalizedDownload = (await _downloadRepository.GetByIdAsync(download.Id))!;
            Assert.Equal(DownloadStatus.Moved, finalizedDownload.Status);
            var tracks = await _audiobookFileRepository.GetByAudiobookIdAsync(audiobook.Id);
            var snapshot = Listenarr.Application.Audiobooks.Files.RecordingSnapshot.FromFiles(tracks);
            Assert.Equal(snapshot.Version, finalizedDownload.GetMetadataString("VerifiedRecordingVersion"));
            Assert.Equal(snapshot, (await _audiobookFileRepository.GetRecordingSnapshotsAsync())[audiobook.Id]);
            Assert.Equal(
                bool.TrueString,
                finalizedDownload.GetMetadataString(Download.SourceRetainedMetadataKey));
            Assert.Equal(ProcessingJobStatus.Completed, (await _downloadProcessingJobRepository.GetByIdAsync(job.Id))!.Status);
            var persistedOperation = await _provider
                .GetRequiredService<IQuickAddOperationRepository>()
                .GetByIdAsync(operation.Id);
            Assert.NotNull(persistedOperation);
            Assert.Equal(QuickAddOperationState.Imported, persistedOperation!.State);
            var page = await _historyRepository.QueryAsync(new HistoryQuery
            {
                CorrelationId = "finalization-success"
            });
            var imported = Assert.Single(page.Records, entry =>
                entry.EventType == HistoryEvents.Imported &&
                entry.Outcome == HistoryOutcome.Succeeded);
            using var details = JsonDocument.Parse(imported.Data!);
            Assert.True(details.RootElement.GetProperty("SourceRetentionKnown").GetBoolean());
            Assert.True(details.RootElement.GetProperty(Download.SourceRetainedMetadataKey).GetBoolean());
        }

        [Fact]
        public async Task FinalizeAsync_RejectsRegisteredFileSizeThatDiffersFromOutputProof()
        {
            var audiobook = await CreateAudiobook();
            var importedOutput = await RegisterAudioOutputAsync(audiobook);
            var client = await CreateDownloadClientConfiguration();
            var download = await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobook(audiobook)
                .WithDownloadClientConfiguration(client)
                .WithStatus(DownloadStatus.ImportPending)
                .Build());
            var job = CreateFinalizableJob(download);
            job.JobData[ImportFinalizationService.ImportedAudioOutputsJobDataKey] =
                JsonSerializer.Serialize(new[] { importedOutput });
            await _downloadProcessingJobRepository.AddAsync(job);

            var contextFactory = _provider.GetRequiredService<IDbContextFactory<ListenArrDbContext>>();
            await using (var db = await contextFactory.CreateDbContextAsync())
            {
                var registeredFile = await db.AudiobookFiles
                    .SingleAsync(file => file.Path == importedOutput.Path);
                registeredFile.Size = importedOutput.Length + 60;
                await db.SaveChangesAsync();
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _provider.GetRequiredService<IImportFinalizationService>().FinalizeAsync(
                    job.Id,
                    download.Id,
                    audiobook.Id,
                    audiobook.Title ?? download.Title,
                    client.Id,
                    "finalization-registered-size-mismatch",
                    sourceRetained: null));

            Assert.Equal(
                DownloadStatus.ImportPending,
                (await _downloadRepository.GetByIdAsync(download.Id))!.Status);
            Assert.Equal(
                ProcessingJobStatus.Processing,
                (await _downloadProcessingJobRepository.GetByIdAsync(job.Id))!.Status);
        }

        [Fact]
        public async Task FinalizeAsync_RejectsMissingDurableAudioOutputProof()
        {
            var audiobook = await CreateAudiobook();
            var client = await CreateDownloadClientConfiguration();
            var download = await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobook(audiobook)
                .WithDownloadClientConfiguration(client)
                .WithStatus(DownloadStatus.ImportPending)
                .Build());
            var job = CreateFinalizableJob(download);
            await _downloadProcessingJobRepository.AddAsync(job);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _provider.GetRequiredService<IImportFinalizationService>().FinalizeAsync(
                    job.Id,
                    download.Id,
                    audiobook.Id,
                    audiobook.Title ?? download.Title,
                    client.Id,
                    "finalization-no-output-proof",
                    sourceRetained: null));

            Assert.Equal(
                DownloadStatus.ImportPending,
                (await _downloadRepository.GetByIdAsync(download.Id))!.Status);
        }

        [Fact]
        public async Task FinalizeAsync_RequiresEveryPersistedOutputToBeRegistered()
        {
            var audiobook = await CreateAudiobook();
            var registeredOutput = await RegisterAudioOutputAsync(audiobook);
            var unregisteredOutput = await CreateAudioOutputAsync(audiobook);
            var client = await CreateDownloadClientConfiguration();
            var download = await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobook(audiobook)
                .WithDownloadClientConfiguration(client)
                .WithStatus(DownloadStatus.ImportPending)
                .Build());
            var job = CreateFinalizableJob(download);
            job.JobData[ImportFinalizationService.ImportedAudioOutputsJobDataKey] =
                JsonSerializer.Serialize(new[] { registeredOutput, unregisteredOutput });
            await _downloadProcessingJobRepository.AddAsync(job);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _provider.GetRequiredService<IImportFinalizationService>().FinalizeAsync(
                    job.Id,
                    download.Id,
                    audiobook.Id,
                    audiobook.Title ?? download.Title,
                    client.Id,
                    "finalization-partial-registration",
                    sourceRetained: null));

            Assert.Equal(
                DownloadStatus.ImportPending,
                (await _downloadRepository.GetByIdAsync(download.Id))!.Status);
        }

        [Fact]
        public async Task FinalizeAsync_BlocksCleanupWhenPublicationJournalIsUnresolved()
        {
            var audiobook = await CreateAudiobook();
            var importedOutput = await RegisterAudioOutputAsync(audiobook);
            var client = await CreateDownloadClientConfiguration();
            var download = await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobook(audiobook)
                .WithDownloadClientConfiguration(client)
                .WithStatus(DownloadStatus.ImportPending)
                .Build());
            var job = CreateFinalizableJob(download);
            job.JobData[ImportFinalizationService.ImportedAudioOutputsJobDataKey] =
                JsonSerializer.Serialize(new[] { importedOutput });
            await _downloadProcessingJobRepository.AddAsync(job);

            await using (var db = await _provider
                .GetRequiredService<IDbContextFactory<ListenArrDbContext>>()
                .CreateDbContextAsync())
            {
                db.CompatibilityFilePublicationJournals.Add(
                    new CompatibilityFilePublicationJournal
                    {
                        OperationId = Guid.NewGuid(),
                        SourcePath = Path.Combine(audiobook.BasePath!, "source.m4b"),
                        DestinationPath = importedOutput.Path,
                        SourceSha256 = new string('a', 64),
                        State = CompatibilityFilePublicationState.TargetVerified,
                        AudiobookId = audiobook.Id
                    });
                await db.SaveChangesAsync();
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _provider.GetRequiredService<IImportFinalizationService>().FinalizeAsync(
                    job.Id,
                    download.Id,
                    audiobook.Id,
                    audiobook.Title ?? download.Title,
                    client.Id,
                    "finalization-unresolved-publication",
                    sourceRetained: null));

            Assert.Equal(
                DownloadStatus.ImportPending,
                (await _downloadRepository.GetByIdAsync(download.Id))!.Status);
        }

        [Fact]
        public async Task FinalizeAsync_BlocksCleanupWhenFileMutationJournalIsUnresolved()
        {
            var audiobook = await CreateAudiobook();
            var importedOutput = await RegisterAudioOutputAsync(audiobook);
            var client = await CreateDownloadClientConfiguration();
            var download = await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobook(audiobook)
                .WithDownloadClientConfiguration(client)
                .WithStatus(DownloadStatus.ImportPending)
                .Build());
            var job = CreateFinalizableJob(download);
            job.JobData[ImportFinalizationService.ImportedAudioOutputsJobDataKey] =
                JsonSerializer.Serialize(new[] { importedOutput });
            await _downloadProcessingJobRepository.AddAsync(job);

            await using (var db = await _provider
                .GetRequiredService<IDbContextFactory<ListenArrDbContext>>()
                .CreateDbContextAsync())
            {
                db.FileMutationJournals.Add(
                    new FileMutationJournal
                    {
                        OperationId = Guid.NewGuid(),
                        Action = FileAction.Copy,
                        SourcePath = Path.Combine(audiobook.BasePath!, "source.m4b"),
                        DestinationPath = importedOutput.Path,
                        SourceParentDirectoryObjectIdentity = "source-parent",
                        DestinationParentDirectoryObjectIdentity = "destination-parent",
                        SourcePhysicalObjectIdentity = "source-file",
                        SourceLength = importedOutput.Length,
                        State = FileMutationJournalState.TargetVerified,
                        AudiobookId = audiobook.Id
                    });
                await db.SaveChangesAsync();
            }

            await Assert.ThrowsAsync<Listenarr.Application.Common.Exceptions.ApplicationConflictException>(() =>
                _provider.GetRequiredService<IImportFinalizationService>().FinalizeAsync(
                    job.Id,
                    download.Id,
                    audiobook.Id,
                    audiobook.Title ?? download.Title,
                    client.Id,
                    "finalization-unresolved-file-mutation",
                    sourceRetained: null));

            Assert.Equal(
                DownloadStatus.ImportPending,
                (await _downloadRepository.GetByIdAsync(download.Id))!.Status);
        }

        [Fact]
        public async Task FinalizeAsync_RejectsOutputChangedAfterItWasRecorded()
        {
            var audiobook = await CreateAudiobook();
            var importedOutput = await RegisterAudioOutputAsync(audiobook);
            await File.WriteAllBytesAsync(importedOutput.Path, [1, 2, 3, 4, 5]);
            var client = await CreateDownloadClientConfiguration();
            var download = await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobook(audiobook)
                .WithDownloadClientConfiguration(client)
                .WithStatus(DownloadStatus.ImportPending)
                .Build());
            var job = CreateFinalizableJob(download);
            job.JobData[ImportFinalizationService.ImportedAudioOutputsJobDataKey] =
                JsonSerializer.Serialize(new[] { importedOutput });
            await _downloadProcessingJobRepository.AddAsync(job);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _provider.GetRequiredService<IImportFinalizationService>().FinalizeAsync(
                    job.Id,
                    download.Id,
                    audiobook.Id,
                    audiobook.Title ?? download.Title,
                    client.Id,
                    "finalization-changed-output",
                    sourceRetained: null));

            Assert.Equal(
                DownloadStatus.ImportPending,
                (await _downloadRepository.GetByIdAsync(download.Id))!.Status);
        }

        [Theory]
        [InlineData(99.99, 4)]
        [InlineData(100, 5)]
        [InlineData(100, 0)]
        public async Task Deluge_RejectsIncompleteOrTruncatedFiles(double progress, int size)
        {
            var file = await CreateAudioOutputAsync(await CreateAudiobook());
            var download = new Download { AudiobookId = 1 };
            download.SetExternalId("hash");
            var item = new QueueItem
            {
                Id = "hash",
                Status = "completed",
                Progress = progress,
                SourceFiles = [file.Path],
                ReportedFileSizes = [size]
            };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DelugeImportManifest.CaptureAsync(download, item, default));
        }

        [Theory]
        [InlineData("changed")]
        [InlineData("missing-track")]
        [InlineData("valid")]
        public async Task Deluge_RequiresVerifiedAudioAtCommitAndCleanup(string scenario)
        {
            var audiobook = await _audiobookRepository.AddAsync(new AudiobookBuilder()
                .WithBasePath(FileService.GetTempDirectory("deluge-library")).Build());
            var output = await RegisterAudioOutputAsync(audiobook);
            var client = await CreateDownloadClientConfiguration();
            var download = await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobook(audiobook).WithDownloadClientConfiguration(client)
                .WithExternalId("hash").WithStatus(DownloadStatus.ImportPending).Build());
            var job = CreateFinalizableJob(download);
            var source = Path.Join(FileService.GetTempDirectory("deluge-test"), "book.m4b");
            File.Copy(output.Path, source);
            var item = new QueueItem
            {
                Id = "hash",
                Status = "completed",
                Progress = 100,
                SourceFiles = [source],
                ReportedFileSizes = [4]
            };
            if (scenario == "missing-track")
            {
                File.Copy(source, source + ".mp3");
                item.SourceFiles.Add(source + ".mp3");
                item.ReportedFileSizes.Add(4);
            }
            job.JobData[DelugeImportManifest.Key] = JsonSerializer.Serialize(
                await DelugeImportManifest.CaptureAsync(download, item, default));
            job.JobData[ImportFinalizationService.ImportedAudioOutputsJobDataKey] =
                JsonSerializer.Serialize(new[] { output });
            await _downloadProcessingJobRepository.AddAsync(job);
            var service = Assert.IsType<ImportFinalizationService>(_provider.GetRequiredService<IImportFinalizationService>());
            Task Commit() => service.FinalizeAsync(job.Id, download.Id, audiobook.Id,
                "Book", client.Id, "deluge-test", sourceRetained: false);
            if (scenario == "changed")
                await File.WriteAllBytesAsync(output.Path, [9, 8, 7, 6]);
            if (scenario != "valid")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(Commit);
                Assert.Equal(DownloadStatus.ImportPending, (await _downloadRepository.GetByIdAsync(download.Id))!.Status);
            }
            else
            {
                await Commit();
                var committed = Assert.Single(await _downloadProcessingJobRepository.GetByDownloadIdAsync(download.Id));
                var moved = (await _downloadRepository.GetByIdAsync(download.Id))!;
                Assert.Equal(DownloadStatus.Moved, moved.Status);
                Task Verify() => service.VerifyDelugeCleanupAsync(committed, moved, item, default);
                await Verify();
                await File.WriteAllBytesAsync(source, [9, 8, 7, 6]);
                await Assert.ThrowsAsync<InvalidOperationException>(Verify);
                File.Copy(output.Path, source, overwrite: true);
                await File.WriteAllBytesAsync(output.Path, [9, 8, 7, 6]);
                await Assert.ThrowsAsync<InvalidOperationException>(Verify);
            }
        }

        [Fact]
        public void Deluge_RejectsGapsOnlyForExplicitNumberedTracks()
        {
            DelugeImportManifest.ValidateNumbering(["Chapter 1.mp3", "Chapter 3.mp3"]);
            DelugeImportManifest.ValidateNumbering(["Book 01 of 02.mp3", "Book 02 of 02.mp3", "cover.jpg"]);
            Assert.Throws<InvalidOperationException>(() =>
                DelugeImportManifest.ValidateNumbering(["Book 001 of 003.mp3", "Book 003 of 003.mp3"]));
        }

        private DownloadProcessingJob CreateFinalizableJob(Download download)
        {
            var job = new DownloadProcessingJobBuilder()
                .WithDownload(download)
                .WithStatus(ProcessingJobStatus.Processing)
                .Build();
            job.SetCheckpoint("FilesImported");
            job.SetCheckpoint("ClientMarkedImported");
            job.SetCheckpoint("ScanEnqueued", Guid.NewGuid().ToString());
            return job;
        }

        private async Task<ImportedAudioOutput> RegisterAudioOutputAsync(Audiobook audiobook)
        {
            var output = await CreateAudioOutputAsync(audiobook);
            Assert.True(await _provider.GetRequiredService<IAudiobookFileService>()
                .EnsureAudiobookFileAsync(audiobook, output.Path, "test"));
            return output;
        }

        private static async Task<ImportedAudioOutput> CreateAudioOutputAsync(Audiobook audiobook)
        {
            var path = Path.Combine(
                audiobook.BasePath!,
                $"{Guid.NewGuid():N}.m4b");
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
            return new ImportedAudioOutput(path, new FileInfo(path).Length);
        }

        private sealed record ImportedAudioOutput(string Path, long Length);
    }
}
