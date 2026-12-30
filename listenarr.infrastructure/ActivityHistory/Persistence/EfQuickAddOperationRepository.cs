using Listenarr.Domain.Common;
using Listenarr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Listenarr.Infrastructure.ActivityHistory.Persistence;

public sealed class EfQuickAddOperationRepository(ListenArrDbContext db)
    : IQuickAddOperationRepository
{
    public Task<QuickAddOperation?> GetByIdAsync(
        string operationId,
        CancellationToken cancellationToken = default) =>
        db.QuickAddOperations
            .AsNoTracking()
            .SingleOrDefaultAsync(operation => operation.Id == operationId, cancellationToken);

    public Task<QuickAddOperation?> GetByRequestKeyAsync(
        string requestKey,
        CancellationToken cancellationToken = default) =>
        db.QuickAddOperations
            .AsNoTracking()
            .SingleOrDefaultAsync(
                operation => operation.RequestKey == requestKey
                    && operation.State != QuickAddOperationState.Imported,
                cancellationToken);

    public Task<QuickAddOperation?> GetByAudiobookIdAsync(
        int audiobookId,
        CancellationToken cancellationToken = default) =>
        db.QuickAddOperations
            .AsNoTracking()
            .SingleOrDefaultAsync(operation => operation.AudiobookId == audiobookId, cancellationToken);

    public async Task<IReadOnlyList<QuickAddOperation>> GetUnresolvedAsync(
        CancellationToken cancellationToken = default) =>
        await db.QuickAddOperations
            .AsNoTracking()
            .Where(operation => operation.State != QuickAddOperationState.Imported)
            // A later library scan can satisfy a book independently of a failed import.
            // Hide the obsolete spinner without recording a successful download or altering history.
            .Where(o => !(o.State == QuickAddOperationState.ImportPending
                && db.DownloadProcessingJobs.Any(j => j.Id == o.ProcessingJobId
                    && j.DownloadId == o.DownloadId && j.Status == ProcessingJobStatus.Failed)
                && db.Downloads.Any(d => d.Id == o.DownloadId && d.AudiobookId == o.AudiobookId
                    && d.Status == DownloadStatus.ImportBlocked)
                && db.AudiobookFiles.Any(f => f.AudiobookId == o.AudiobookId
                    && f.CreatedAt > o.UpdatedAt && f.Size > 0 && f.PathIdentityState == PathIdentityState.Valid
                    && f.PhysicalObjectIdentity != null && f.Source != null && f.Source.StartsWith("LibraryScan")
                    && db.History.Any(h => h.AudiobookId == o.AudiobookId && h.Timestamp >= f.CreatedAt
                        && h.Source == "LibraryScan" && h.Outcome == HistoryOutcome.Succeeded
                        && (h.EventType == "File Added" || h.EventType == "File Replaced")))))
            .OrderByDescending(operation => operation.UpdatedAt)
            .ToListAsync(cancellationToken);

    public Task<int?> GetNextSearchAudiobookIdAsync(CancellationToken cancellationToken = default) =>
        db.PendingQuickAddSearches()
            .OrderBy(operation => operation.UpdatedAt)
            .ThenBy(operation => operation.AudiobookId)
            .Select(operation => (int?)operation.AudiobookId)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<int> ReconcileImportedAsync(CancellationToken cancellationToken = default)
    {
        // Manual imports and jobs created before the Quick Add link was recorded
        // can finish without notifying the operation. Never infer success solely
        // from a missing client item or a matching title.
        var candidates = db.QuickAddOperations.Where(operation =>
            operation.State != QuickAddOperationState.Imported
            && !db.Downloads.Any(download =>
                download.AudiobookId == operation.AudiobookId
                && download.Status != DownloadStatus.Moved
                && download.Status != DownloadStatus.Failed)
            && !db.DownloadProcessingJobs.Any(job =>
                (job.QuickAddOperationId == operation.Id || job.Id == operation.ProcessingJobId)
                && job.Status != ProcessingJobStatus.Completed
                && job.Status != ProcessingJobStatus.Failed)
            && db.AudiobookFiles.Any(file =>
                file.AudiobookId == operation.AudiobookId
                && file.CreatedAt >= operation.CreatedAt
                && file.Size > 0
                && file.PathIdentityState == PathIdentityState.Valid
                && file.PhysicalObjectIdentity != null
                && db.History.Any(history =>
                    history.AudiobookId == operation.AudiobookId
                    && history.Timestamp >= file.CreatedAt
                    && history.Outcome == HistoryOutcome.Succeeded
                    && ((history.EventType == HistoryEvents.Imported
                            && operation.DownloadId != null
                            && history.DownloadId == operation.DownloadId.ToUpper())
                        || (file.Source == "manual-import"
                            && history.Source == "manual-import"
                            && history.EventType == "File Added")))));

        var now = DateTime.UtcNow;
        if (db.Database.IsRelational())
        {
            return await candidates.ExecuteUpdateAsync(setters => setters
                .SetProperty(operation => operation.State, QuickAddOperationState.Imported)
                .SetProperty(operation => operation.FailureReason, (string?)null)
                .SetProperty(operation => operation.UpdatedAt, now), cancellationToken);
        }

        var matches = await candidates.ToListAsync(cancellationToken);
        foreach (var operation in matches)
        {
            operation.State = QuickAddOperationState.Imported;
            operation.FailureReason = null;
            operation.UpdatedAt = now;
        }
        if (matches.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
        return matches.Count;
    }

    public async Task<bool> AdvanceAsync(
        int audiobookId,
        QuickAddOperationState state,
        string? selectedRelease = null,
        string? downloadClientId = null,
        string? downloadId = null,
        string? processingJobId = null,
        string? failureReason = null,
        CancellationToken cancellationToken = default)
    {
        var targetOrder = QuickAddOperation.StateOrder(state);
        if (!db.Database.IsRelational())
        {
            var operation = await db.QuickAddOperations
                .SingleOrDefaultAsync(candidate => candidate.AudiobookId == audiobookId, cancellationToken);
            if (operation == null
                || operation.State is QuickAddOperationState.Imported
                || (operation.State == QuickAddOperationState.NoMatchingReleases
                    && state != QuickAddOperationState.Imported)
                || operation.State == QuickAddOperationState.FailedNeedsAttention
                || QuickAddOperation.StateOrder(operation.State) > targetOrder
                || (state == QuickAddOperationState.FailedNeedsAttention
                    && processingJobId == null
                    && QuickAddOperation.StateOrder(operation.State)
                        >= QuickAddOperation.StateOrder(QuickAddOperationState.ImportPending)))
            {
                return false;
            }

            operation.State = state;
            operation.UpdatedAt = DateTime.UtcNow;
            operation.SelectedRelease = selectedRelease ?? operation.SelectedRelease;
            operation.DownloadClientId = downloadClientId ?? operation.DownloadClientId;
            operation.DownloadId = downloadId ?? operation.DownloadId;
            operation.ProcessingJobId = processingJobId ?? operation.ProcessingJobId;
            operation.FailureReason = failureReason ?? operation.FailureReason;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }

        var activeStates = Enum.GetValues<QuickAddOperationState>()
            .Where(candidate =>
                candidate != QuickAddOperationState.Imported
                && (candidate != QuickAddOperationState.NoMatchingReleases
                    || state == QuickAddOperationState.Imported)
                && candidate != QuickAddOperationState.FailedNeedsAttention
                && QuickAddOperation.StateOrder(candidate) <= targetOrder)
            .ToArray();
        if (state == QuickAddOperationState.FailedNeedsAttention
            && processingJobId == null)
        {
            activeStates = activeStates
                .Where(candidate =>
                    QuickAddOperation.StateOrder(candidate)
                        < QuickAddOperation.StateOrder(QuickAddOperationState.ImportPending))
                .ToArray();
        }

        var updatedAt = DateTime.UtcNow;
        var affected = await db.QuickAddOperations
            .Where(operation =>
                operation.AudiobookId == audiobookId
                && activeStates.Contains(operation.State))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(operation => operation.State, state)
                .SetProperty(operation => operation.UpdatedAt, updatedAt)
                .SetProperty(operation => operation.SelectedRelease, operation =>
                    selectedRelease ?? operation.SelectedRelease)
                .SetProperty(operation => operation.DownloadClientId, operation =>
                    downloadClientId ?? operation.DownloadClientId)
                .SetProperty(operation => operation.DownloadId, operation =>
                    downloadId ?? operation.DownloadId)
                .SetProperty(operation => operation.ProcessingJobId, operation =>
                    processingJobId ?? operation.ProcessingJobId)
                .SetProperty(operation => operation.FailureReason, operation =>
                    failureReason ?? operation.FailureReason), cancellationToken);
        return affected > 0;
    }

    public async Task<bool> RetryAsync(
        string operationId,
        CancellationToken cancellationToken = default)
    {
        var operation = await db.QuickAddOperations
            .SingleOrDefaultAsync(candidate => candidate.Id == operationId, cancellationToken);
        if (operation == null
            || operation.State is not (
                QuickAddOperationState.NoMatchingReleases
                or QuickAddOperationState.FailedNeedsAttention))
        {
            return false;
        }

        operation.Attempt++;
        operation.FailureReason = null;
        operation.SelectedRelease = null;
        operation.UpdatedAt = DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(operation.ProcessingJobId))
        {
            var job = await db.DownloadProcessingJobs
                .SingleOrDefaultAsync(
                    candidate => candidate.Id == operation.ProcessingJobId,
                    cancellationToken);
            var download = operation.DownloadId == null
                ? null
                : await db.Downloads.SingleOrDefaultAsync(
                    candidate => candidate.Id == operation.DownloadId,
                    cancellationToken);
            if (job?.Status == ProcessingJobStatus.Failed && download != null)
            {
                job.RetryCount = 0;
                job.ErrorMessage = null;
                job.CompletedAt = null;
                job.NextRetryAt = null;
                job.UnStuck("Manually retried from Activity.");
                job.ActiveDeduplicationKey = job.DownloadId.Trim().ToUpperInvariant();
                download.Unblock();
                operation.State = QuickAddOperationState.ImportPending;
                operation.ProcessingJobId = job.Id;
            }
            else
            {
                operation.State = QuickAddOperationState.SearchPending;
                operation.DownloadId = null;
                operation.DownloadClientId = null;
                operation.ProcessingJobId = null;
                var audiobook = await db.Audiobooks
                    .SingleOrDefaultAsync(candidate => candidate.Id == operation.AudiobookId, cancellationToken);
                if (audiobook != null)
                {
                    audiobook.LastSearchTime = null;
                }
            }
        }
        else
        {
            operation.State = QuickAddOperationState.SearchPending;
            operation.DownloadId = null;
            operation.DownloadClientId = null;
            var audiobook = await db.Audiobooks
                .SingleOrDefaultAsync(candidate => candidate.Id == operation.AudiobookId, cancellationToken);
            if (audiobook != null)
            {
                audiobook.LastSearchTime = null;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task LinkDiagnosticAsync(
        string operationId,
        int diagnosticId,
        CancellationToken cancellationToken = default)
    {
        var updatedAt = DateTime.UtcNow;
        await db.QuickAddOperations
            .Where(operation =>
                operation.Id == operationId
                && operation.State != QuickAddOperationState.Imported)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(operation => operation.DiagnosticId, diagnosticId)
                .SetProperty(operation => operation.UpdatedAt, updatedAt), cancellationToken);
    }
}
