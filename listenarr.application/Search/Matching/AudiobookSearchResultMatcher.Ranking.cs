using System.Text.RegularExpressions;

namespace Listenarr.Application.Search.Matching
{
    public static partial class AudiobookSearchResultMatcher
    {
        [GeneratedRegex(@"\b(?:(?:books|volumes|vols)\.?\s*#?\d+\s*(?:[-\u2013\u2014&+,]|to|through|and)\s*#?\d+|omnibus|box(?:ed)?\s*set|complete\s+(?:series|trilogy|collection|saga)|series\s+collection)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex CollectionMarker();

        private static bool IsCollection(string? title) =>
            title != null && CollectionMarker().IsMatch(title);

        // A single word like "Hero" can occur inside many unrelated titles.
        private static bool NeedsAuthorConfirmation(Audiobook book) =>
            book.Authors?.Any(author => !string.IsNullOrWhiteSpace(author)) == true
            && SignificantTokens(book.Title).Count == 1;

        private static bool HasDifferentNarrator(Audiobook book, SearchResult result) =>
            book.Narrators?.Any(name => !string.IsNullOrWhiteSpace(name)) == true
            && !string.IsNullOrWhiteSpace(result.Narrator)
            && Normalize(result.Narrator).Trim() is not ("unknown" or "unknown narrator");

        public static IEnumerable<QualityScore> RankEligible(Audiobook book, IEnumerable<QualityScore> scores) =>
            scores.Where(score => !score.IsRejected)
                .Select(score => (Score: score, Match: EvaluateIdentity(book, score.SearchResult)))
                .Where(item => item.Match.IsAccepted)
                .OrderByDescending(item => item.Match.Confidence)
                .ThenByDescending(item => item.Match.PositiveEvidence.Contains("NarratorMatch"))
                .ThenByDescending(item => item.Score.TotalScore)
                .ThenByDescending(item => string.Equals(item.Score.SearchResult.DownloadType, "torrent", StringComparison.OrdinalIgnoreCase)
                    ? item.Score.SearchResult.Seeders ?? 0 : 0)
                .Select(item => item.Score);
    }
}
