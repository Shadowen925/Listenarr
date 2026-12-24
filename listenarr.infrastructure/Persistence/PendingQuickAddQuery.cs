namespace Listenarr.Infrastructure.Persistence;

internal static class PendingQuickAddQuery
{
    // Both workers use the same predicate so a new request belongs to only one
    // queue. Include interrupted first searches so a restart cannot strand them.
    internal static IQueryable<QuickAddOperation> PendingQuickAddSearches(this ListenArrDbContext db) =>
        db.QuickAddOperations.Where(operation =>
            (operation.State == QuickAddOperationState.SearchPending
                || operation.State == QuickAddOperationState.Searching
                || operation.State == QuickAddOperationState.EvaluatingReleases
                || operation.State == QuickAddOperationState.DownloadSubmissionPending)
            && db.Audiobooks.Any(book =>
                book.Id == operation.AudiobookId && book.Monitored
                && book.QualityProfileId != null && book.LastSearchTime == null));
}
