using Listenarr.Tests.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Listenarr.Tests.Features.Infrastructure.Persistence;

[Trait("Name", "EfQuickAddOperationRepositoryTests")]
[Trait("Category", "Infrastructure")]
public sealed class EfQuickAddOperationRepositoryTests : BaseTests
{
    [Fact]
    public async Task QuickAddSearches_AreOrderedAndSeparateFromScheduledRetries()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ListenArrDbContext>().UseSqlite(connection).Options;
        await using var db = new ListenArrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var profile = new QualityProfile { Name = "Test" };
        var books = Enumerable.Range(0, 5).Select(i => new Audiobook
        {
            Title = $"Book {i}",
            QualityProfile = profile,
            Monitored = i != 3,
            LastSearchTime = i == 4 ? DateTime.UnixEpoch : null
        }).ToArray();
        db.Audiobooks.AddRange(books);
        await db.SaveChangesAsync();
        var interrupted = NewOperation(books[2].Id, "interrupted", DateTime.UnixEpoch);
        interrupted.State = QuickAddOperationState.Searching;
        db.QuickAddOperations.AddRange(
            NewOperation(books[1].Id, "pending"),
            interrupted,
            NewOperation(books[3].Id, "unmonitored", DateTime.UnixEpoch),
            NewOperation(books[4].Id, "retry", DateTime.UnixEpoch));
        await db.SaveChangesAsync();

        var operations = new EfQuickAddOperationRepository(db);
        var repository = new Listenarr.Infrastructure.Persistence.Repositories.AudiobookRepository(db);
        var due = await repository.GetMonitoredAudiobooksForSearchAsync(DateTime.UtcNow);
        Assert.Equal([books[0].Id, books[4].Id], due.Select(book => book.Id).Order());
        Assert.Equal(books[2].Id, await operations.GetNextSearchAudiobookIdAsync());
        books[2].LastSearchTime = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.Equal(books[1].Id, await operations.GetNextSearchAudiobookIdAsync());
        books[1].Monitored = false;
        await db.SaveChangesAsync();
        Assert.Null(await operations.GetNextSearchAudiobookIdAsync());
    }

    [Theory]
    [InlineData("download", QuickAddOperationState.ImportPending)]
    [InlineData("manual-import", QuickAddOperationState.Downloading)]
    [InlineData("manual-import", QuickAddOperationState.FailedNeedsAttention)]
    [InlineData("manual-import", QuickAddOperationState.NoMatchingReleases)]
    public async Task ReconcileImportedAsync_RequiresRegistrationAndMatchingSuccessAfterWorkEnds(
        string source, QuickAddOperationState state)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ListenArrDbContext>().UseSqlite(connection).Options;
        await using var db = new ListenArrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var book = new Audiobook { Title = "Test recording" };
        db.Audiobooks.Add(book);
        await db.SaveChangesAsync();
        var operation = NewOperation(book.Id, "import-recovery");
        operation.State = state;
        operation.DownloadId = "download-a";
        operation.FailureReason = "Stale status";
        db.QuickAddOperations.Add(operation);
        var manual = source == "manual-import";
        var history = new History
        {
            AudiobookId = book.Id,
            AudiobookTitle = book.Title,
            EventType = manual ? "File Added" : HistoryEvents.Imported,
            Source = manual ? source : "DownloadImport",
            DownloadId = manual ? null : "DOWNLOAD-A",
            Outcome = HistoryOutcome.Succeeded,
            Timestamp = DateTime.UtcNow
        };
        db.History.Add(history);
        await db.SaveChangesAsync();
        var repository = new EfQuickAddOperationRepository(db);
        Assert.Equal(0, await repository.ReconcileImportedAsync());

        var boundary = Path.GetTempPath();
        var path = Path.Combine(boundary, "Test recording.m4b");
        var file = AudiobookFile.CreateUnresolved(path);
        file.AudiobookId = book.Id;
        file.Size = 1024;
        file.Source = source;
        file.CreatedAt = history.Timestamp.AddSeconds(-1);
        file.ApplyPathIdentity(path, AudiobookFilePathIdentity.CreateValid(
            path, FileSystemPathSemantics.CurrentHostDefault, FileSystemCaseSensitivityMode.Auto, boundary));
        file.ApplyPhysicalObjectIdentity("test-recording", DateTime.UtcNow);
        db.AudiobookFiles.Add(file);
        history.DownloadId = "OTHER";
        history.Source = "Scan";
        await db.SaveChangesAsync();
        Assert.Equal(0, await repository.ReconcileImportedAsync());

        history.DownloadId = manual ? null : "DOWNLOAD-A";
        history.Source = manual ? source : "DownloadImport";
        var active = new Download { AudiobookId = book.Id, Status = DownloadStatus.Downloading };
        db.Downloads.Add(active);
        await db.SaveChangesAsync();
        Assert.Equal(0, await repository.ReconcileImportedAsync());

        db.Downloads.Remove(active);
        await db.SaveChangesAsync();
        Assert.Equal(1, await repository.ReconcileImportedAsync());
        Assert.Equal(0, await repository.ReconcileImportedAsync());
        Assert.Empty(await repository.GetUnresolvedAsync());
        var resolved = await db.QuickAddOperations.AsNoTracking().SingleAsync();
        Assert.Equal(QuickAddOperationState.Imported, resolved.State);
        Assert.Null(resolved.FailureReason);
    }

    [Fact]
    public async Task AdvanceAsync_IsDurableAndRejectsStaleStateRegression()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ListenArrDbContext>()
            .UseSqlite(connection)
            .Options;
        await using (var db = new ListenArrDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.QuickAddOperations.Add(NewOperation(1, "durable"));
            await db.SaveChangesAsync();

            var repository = new EfQuickAddOperationRepository(db);
            Assert.True(await repository.AdvanceAsync(
                1,
                QuickAddOperationState.Queued,
                downloadId: "download-1"));
            Assert.False(await repository.AdvanceAsync(
                1,
                QuickAddOperationState.Searching));
            Assert.True(await repository.AdvanceAsync(
                1,
                QuickAddOperationState.ImportPending));
            Assert.False(await repository.AdvanceAsync(
                1,
                QuickAddOperationState.DownloadCompleted));
        }

        await using var reload = new ListenArrDbContext(options);
        var persisted = await reload.QuickAddOperations.SingleAsync();
        Assert.Equal(QuickAddOperationState.ImportPending, persisted.State);
        Assert.Equal("download-1", persisted.DownloadId);
    }

    [Fact]
    public async Task AdvanceAsync_FailedStateUsesRelationallyTranslatablePredicate()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ListenArrDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ListenArrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var searchOperation = NewOperation(1, "failure-state");
        var importOperation = NewOperation(2, "import-failure-state");
        importOperation.State = QuickAddOperationState.ImportPending;
        db.QuickAddOperations.AddRange(searchOperation, importOperation);
        await db.SaveChangesAsync();

        var repository = new EfQuickAddOperationRepository(db);

        Assert.True(await repository.AdvanceAsync(
            1,
            QuickAddOperationState.FailedNeedsAttention,
            failureReason: "Search failed"));
        Assert.False(await repository.AdvanceAsync(
            1,
            QuickAddOperationState.Searching));
        Assert.False(await repository.AdvanceAsync(
            2,
            QuickAddOperationState.FailedNeedsAttention,
            failureReason: "Import failed"));
        Assert.True(await repository.AdvanceAsync(
            2,
            QuickAddOperationState.FailedNeedsAttention,
            processingJobId: "job-2",
            failureReason: "Import failed"));
    }

    [Fact]
    public async Task AdvanceAsync_CanResolveNoMatchAfterAnExistingFileSatisfiesTheAudiobook()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ListenArrDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ListenArrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var operation = NewOperation(1, "existing-file-satisfies");
        operation.State = QuickAddOperationState.NoMatchingReleases;
        db.QuickAddOperations.Add(operation);
        await db.SaveChangesAsync();

        Assert.True(await new EfQuickAddOperationRepository(db).AdvanceAsync(
            1,
            QuickAddOperationState.Imported));

        Assert.Equal(
            QuickAddOperationState.Imported,
            (await db.QuickAddOperations.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task GetUnresolvedAsync_ReturnsOldOperationsBeyondActivityHistoryLimits()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ListenArrDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ListenArrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.QuickAddOperations.AddRange(
            Enumerable.Range(1, 250)
                .Select(id => NewOperation(id, $"operation-{id}", updatedAt: DateTime.UnixEpoch)));
        await db.SaveChangesAsync();

        var operations = await new EfQuickAddOperationRepository(db).GetUnresolvedAsync();

        Assert.Equal(250, operations.Count);
        Assert.All(operations, operation => Assert.Equal(DateTime.UnixEpoch, operation.UpdatedAt));
    }

    [Fact]
    public async Task RetryAsync_ResetsSearchFailureAndMakesSearchEligible()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ListenArrDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ListenArrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var audiobook = new Audiobook
        {
            Title = "Retry Search",
            LastSearchTime = DateTime.UtcNow
        };
        db.Audiobooks.Add(audiobook);
        await db.SaveChangesAsync();
        var operation = NewOperation(audiobook.Id, "retry-search");
        operation.State = QuickAddOperationState.NoMatchingReleases;
        db.QuickAddOperations.Add(operation);
        await db.SaveChangesAsync();

        Assert.True(await new EfQuickAddOperationRepository(db).RetryAsync(operation.Id));

        var persisted = await db.QuickAddOperations.SingleAsync();
        var persistedAudiobook = await db.Audiobooks.SingleAsync();
        Assert.Equal(QuickAddOperationState.SearchPending, persisted.State);
        Assert.Equal(1, persisted.Attempt);
        Assert.Null(persisted.FailureReason);
        Assert.Null(persistedAudiobook.LastSearchTime);
    }

    [Fact]
    public async Task FailedImportDisappearsOnlyAfterIndependentScanEvidence()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ListenArrDbContext(new DbContextOptionsBuilder<ListenArrDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var book = new Audiobook { Title = "Recovered recording" };
        db.Audiobooks.Add(book);
        await db.SaveChangesAsync();
        var operation = NewOperation(book.Id, "old");
        operation.State = QuickAddOperationState.ImportPending;
        operation.DownloadId = "download";
        operation.ProcessingJobId = "job";
        db.QuickAddOperations.Add(operation);
        db.Downloads.Add(new Download { Id = "download", AudiobookId = book.Id, Status = DownloadStatus.ImportBlocked });
        db.DownloadProcessingJobs.Add(new DownloadProcessingJob { Id = "job", DownloadId = "download", Status = ProcessingJobStatus.Failed });
        var boundary = Path.GetTempPath();
        var path = Path.Combine(boundary, "Recovered recording.m4b");
        var file = AudiobookFile.CreateUnresolved(path);
        file.AudiobookId = book.Id;
        file.Size = 1024;
        file.Source = "LibraryScan-replacement";
        file.CreatedAt = operation.UpdatedAt.AddHours(1);
        file.ApplyPathIdentity(path, AudiobookFilePathIdentity.CreateValid(
            path, FileSystemPathSemantics.CurrentHostDefault, FileSystemCaseSensitivityMode.Auto, boundary));
        file.ApplyPhysicalObjectIdentity("object", DateTime.UtcNow);
        db.AudiobookFiles.Add(file);
        await db.SaveChangesAsync();
        var repository = new EfQuickAddOperationRepository(db);
        Assert.Single(await repository.GetUnresolvedAsync());
        db.History.Add(new History
        {
            AudiobookId = book.Id,
            AudiobookTitle = book.Title,
            EventType = "File Added",
            Source = "LibraryScan",
            Outcome = HistoryOutcome.Succeeded,
            Timestamp = file.CreatedAt.AddMinutes(1)
        });
        await db.SaveChangesAsync();
        Assert.Empty(await repository.GetUnresolvedAsync());
        Assert.Equal(QuickAddOperationState.ImportPending, (await db.QuickAddOperations.SingleAsync()).State);
    }

    [Fact]
    public async Task RetryAsync_RequeuesFailedImportWithoutStartingAnotherSearch()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ListenArrDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ListenArrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var audiobook = new Audiobook { Title = "Retry Import" };
        db.Audiobooks.Add(audiobook);
        await db.SaveChangesAsync();
        var operation = NewOperation(audiobook.Id, "retry-import");
        operation.State = QuickAddOperationState.FailedNeedsAttention;
        operation.DownloadId = "download-1";
        operation.ProcessingJobId = "job-1";
        db.QuickAddOperations.Add(operation);
        db.Downloads.Add(new Download
        {
            Id = "download-1",
            AudiobookId = audiobook.Id,
            QuickAddOperationId = operation.Id,
            DownloadClientId = "deluge",
            Status = DownloadStatus.ImportBlocked
        });
        db.DownloadProcessingJobs.Add(new DownloadProcessingJob
        {
            Id = "job-1",
            DownloadId = "download-1",
            QuickAddOperationId = operation.Id,
            Status = ProcessingJobStatus.Failed,
            CompletedAt = DateTime.UtcNow,
            ErrorMessage = "Previous import failed"
        });
        await db.SaveChangesAsync();

        Assert.True(await new EfQuickAddOperationRepository(db).RetryAsync(operation.Id));

        var persistedOperation = await db.QuickAddOperations.SingleAsync();
        var persistedDownload = await db.Downloads.SingleAsync();
        var persistedJob = await db.DownloadProcessingJobs.SingleAsync();
        Assert.Equal(QuickAddOperationState.ImportPending, persistedOperation.State);
        Assert.Equal(ProcessingJobStatus.Pending, persistedJob.Status);
        Assert.Null(persistedJob.ErrorMessage);
        Assert.Null(persistedJob.CompletedAt);
        Assert.Equal(DownloadStatus.ImportPending, persistedDownload.Status);
    }

    private static QuickAddOperation NewOperation(
        int audiobookId,
        string requestKey,
        DateTime? updatedAt = null) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            RequestKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(requestKey))),
            AudiobookId = audiobookId,
            AudiobookTitle = requestKey,
            State = QuickAddOperationState.SearchPending,
            CreatedAt = DateTime.UnixEpoch,
            UpdatedAt = updatedAt ?? DateTime.UtcNow
        };
}
