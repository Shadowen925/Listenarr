using Listenarr.Application.Downloads.Stalls;

namespace Listenarr.Infrastructure.HostedServices.Search;

public partial class AutomaticSearchProcessor
{
    private sealed class RejectionDetails(
        Dictionary<SearchResult, AutomaticSearchIndexerOutcome> origins,
        List<string> reasons)
    {
        // Reserve space for profile and blocklist decisions even on very broad queries.
        private int _examples;

        public void Record(SearchResult result, IReadOnlyList<string> conflicts)
        {
            if (_examples >= 30 || !origins.TryGetValue(result, out var entry)) return;
            (entry.RejectedReleases ??= []).Add(new AutomaticSearchRejection(
                SanitizeDiagnosticText(result.Title), conflicts.Take(4).Select(SanitizeDiagnosticText).ToArray()));
            _examples++;
        }

        public void IdentityMismatch(SearchResult result, IReadOnlyList<string> conflicts)
        {
            if (_examples < 15) Record(result, conflicts);
            foreach (var reason in conflicts)
                if (!reasons.Contains(reason)) reasons.Add(reason);
        }

        public int Filter(List<QualityScore> scoredResults, ReleaseRejectionSet rejectedReleases)
        {
            var releaseRejectionCount = scoredResults.RemoveAll(score =>
            {
                if (!rejectedReleases.Matches(score.SearchResult)) return false;
                Record(score.SearchResult, ["PreviouslyRejected"]);
                return true;
            });
            foreach (var score in scoredResults.Where(score => score.IsRejected))
                Record(score.SearchResult, score.RejectionReasons);
            reasons.AddRange(scoredResults
                .Where(result => result.IsRejected)
                .SelectMany(result => result.RejectionReasons)
                .Where(reason => !string.IsNullOrWhiteSpace(reason)));
            if (releaseRejectionCount > 0)
            {
                reasons.Add("PreviouslyRejected");
            }
            return releaseRejectionCount;
        }
    }
}
