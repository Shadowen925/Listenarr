namespace Listenarr.Application.Search.Contracts.Repositories;

public sealed record SearchCheck(int AudiobookId, DateTime SearchTimestamp, int ResultsReturned,
    int IdentityMatchCount, string FinalOutcome, DateTime? NextRetryAt);

public interface IAutomaticSearchDiagnosticRepository
{
    Task<List<SearchCheck>> LatestChecksAsync(int[] ids, CancellationToken ct);

    Task AddAsync(AutomaticSearchDiagnostic diagnostic, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AutomaticSearchDiagnostic>> GetRecentAsync(
        int audiobookId,
        int limit,
        CancellationToken cancellationToken = default);
}
