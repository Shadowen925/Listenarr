using Listenarr.Domain.Common;
using Listenarr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Listenarr.Infrastructure.Downloads.Processing;

// Archive the tracking row only. Preserve its status, release hashes and jobs for
// duplicate prevention, live client matching and manual review.
internal static class ResolvedDownloadArchive
{
    internal static async Task ReconcileAsync(IServiceProvider services, ILogger logger, CancellationToken token)
    {
        var factory = services.GetRequiredService<IDbContextFactory<ListenArrDbContext>>();
        await using var db = await factory.CreateDbContextAsync(token);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var cutoff = now.AddDays(-30);
        var terminal = await db.Downloads.AsNoTracking()
            .Where(d => d.Status == DownloadStatus.ImportBlocked || d.Status == DownloadStatus.Failed)
            .Where(d => d.StartedAt < cutoff && d.StartedAt != default && d.AudiobookId != null)
            .Select(d => d.AudiobookId!.Value).Distinct().ToListAsync(token);
        if (terminal.Count == 0) return;

        var roots = await db.RootFolders.AsNoTracking().Select(r => r.Path).ToListAsync(token);
        var archived = 0;
        var restored = 0;
        foreach (var bookId in terminal)
        {
            token.ThrowIfCancellationRequested();
            var files = await db.AudiobookFiles.AsNoTracking()
                .Where(f => f.AudiobookId == bookId).ToListAsync(token);
            var verified = files.Count > 0 && files.All(f => MatchesLibraryFile(f, roots));
            db.ChangeTracker.Clear();
            // Do filesystem work outside the short database transaction.
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(token) : null;
            var book = await db.Audiobooks.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookId, token);
            var resolved = verified && book != null
                && !await db.FileMutationJournals.AnyAsync(j => j.AudiobookId == bookId
                    && j.State != FileMutationJournalState.Completed
                    && j.State != FileMutationJournalState.OwnerMetadataReconciled, token)
                && !await db.MoveJobs.AnyAsync(j => j.AudiobookId == bookId &&
                    (j.Status == MoveJobStatus.Queued || j.Status == MoveJobStatus.Running
                        || j.Status == MoveJobStatus.RetryScheduled || j.Status == MoveJobStatus.NeedsAttention), token);
            var rows = await db.Downloads.Where(d => d.AudiobookId == bookId).ToListAsync(token);
            resolved &= rows.All(d => d.Status is DownloadStatus.Failed or DownloadStatus.ImportBlocked or DownloadStatus.Moved);
            var protectedIds = await db.DownloadProcessingJobs.AsNoTracking()
                .Where(j => db.Downloads.Any(d => d.Id == j.DownloadId && d.AudiobookId == bookId))
                .Where(j => j.Status == ProcessingJobStatus.Pending || j.Status == ProcessingJobStatus.Processing
                    || j.Status == ProcessingJobStatus.Retry || j.CreatedAt >= cutoff || j.CompletedAt >= cutoff)
                .Select(j => j.DownloadId).ToListAsync(token);

            foreach (var row in rows.Where(d => d.Status is DownloadStatus.Failed or DownloadStatus.ImportBlocked))
            {
                var eligible = resolved && row.StartedAt != default && row.StartedAt < cutoff
                    && !(row.CompletedAt >= cutoff || row.LastImportedAt >= cutoff)
                    && !protectedIds.Contains(row.Id)
                    && !string.Equals(row.GetMetadataString("Activity.Ignored"), "true", StringComparison.OrdinalIgnoreCase)
                    && row.GetMetadataString(Download.KeepVisibleKey) == null
                    && (string.IsNullOrWhiteSpace(row.Asin) || string.IsNullOrWhiteSpace(book?.Asin)
                        || string.Equals(row.Asin, book.Asin, StringComparison.OrdinalIgnoreCase));
                if (eligible && !row.IsArchived())
                {
                    row.SetMetadata(Download.ArchivedAtKey, now.ToString("O"));
                    archived++;
                }
                else if (!eligible && row.Metadata.Remove(Download.ArchivedAtKey))
                {
                    restored++;
                }
            }

            await db.SaveChangesAsync(token);
            if (transaction != null) await transaction.CommitAsync(token);
        }
        logger.LogInformation("Reconciled old download records. Archived {Archived}, restored {Restored}", archived, restored);
    }

    private static bool MatchesLibraryFile(AudiobookFile file, List<string> roots)
    {
        if (file.Size is not > 0 || string.IsNullOrWhiteSpace(file.Path) || !FileUtils.IsAudioFile(file.Path))
        {
            return false;
        }
        try
        {
            return FileSystemSafety.TryValidateMutationTarget(file.Path, roots, out var path, out _)
                && new FileInfo(path).Length == file.Size;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
