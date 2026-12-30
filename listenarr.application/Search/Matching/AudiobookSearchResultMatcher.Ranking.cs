using System.Text.RegularExpressions;

namespace Listenarr.Application.Search.Matching
{
    public static partial class AudiobookSearchResultMatcher
    {
        [GeneratedRegex(@"\b(?:(?:books|volumes|vols)\.?\s*#?\d+\s*(?:[-\u2013\u2014&+,]|to|through|and)\s*#?\d+|omnibus|box(?:ed)?\s*set|complete\s+(?:series|trilogy|collection|saga)|series\s+collection)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex CollectionMarker();

        private static bool IsCollection(string? title) =>
            title != null && CollectionMarker().IsMatch(title);

        // Torznab can put the book title in Artist when a release uses "Title - Author".
        // In that case a matching title alone says nothing about the credited author.
        private static bool NeedsAuthorConfirmation(Audiobook book, SearchResult result) =>
            book.Authors?.Any(author => !string.IsNullOrWhiteSpace(author)) == true
            && (SignificantTokens(book.Title).Count == 1
                || ContainsTitle(result.Artist ?? "", book.Title ?? "")
                || (result.Title?.Contains(" - ", StringComparison.Ordinal) == true
                    && string.Equals(result.DownloadType, "Torrent", StringComparison.OrdinalIgnoreCase)));

        [GeneratedRegex(@"\b(?:read|narrated)\s+by\s*:?\s+(?<credit>[\p{L}\p{M}.'\u2019,& -]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex NarratorCredit();

        private static string? CreditedNarrator(SearchResult result)
        {
            if (!string.IsNullOrWhiteSpace(result.Narrator)
                && Normalize(result.Narrator).Trim() is not ("unknown" or "unknown narrator" or "n a"))
            {
                return result.Narrator;
            }

            var credit = NarratorCredit().Match(result.Title ?? "").Groups["credit"].Value;
            return Tokenize(credit).Count >= 2 && Normalize(credit) is not ("the author" or "unknown narrator")
                ? credit : null;
        }

        private static bool HasDifferentNarrator(Audiobook book, SearchResult result) =>
            book.Narrators?.Any(name => !string.IsNullOrWhiteSpace(name)
                && Normalize(name).Trim() is not ("unknown" or "unknown narrator" or "n a")) == true
            && CreditedNarrator(result) != null;

        // A title-only result may be useful in manual search. Automation must establish
        // the author independently when the library has one, or match the exact ASIN.
        public static AudiobookMatchEvidence EvaluateAutomatic(Audiobook book, SearchResult result)
        {
            var match = EvaluateIdentity(book, result);
            // "Full cast" identifies a production style, not a specific recording.
            // A title and author alone cannot distinguish different performances of a play.
            if (match.IsAccepted && !string.IsNullOrWhiteSpace(book.Asin)
                && !match.PositiveEvidence.Contains("AsinMatch")
                && book.Narrators?.Any(n => !string.IsNullOrWhiteSpace(n) && Normalize(n).Trim() == "full cast") == true
                && (!match.PositiveEvidence.Contains("RuntimeMatch")
                    || !(match.PositiveEvidence.Contains("NarratorMatch")
                        || result.ProductionType == AudiobookProductionType.FullCast)))
            {
                return match with { IsAccepted = false, Confidence = 0, Conflicts = ["UnconfirmedCastRecording"] };
            }

            // Keep other recordings available for manual selection only.
            if (match.IsAccepted && !match.PositiveEvidence.Contains("NarratorMatch")
                && !match.PositiveEvidence.Contains("AsinMatch") && HasDifferentNarrator(book, result))
            {
                return match with { IsAccepted = false, Confidence = 0, Conflicts = ["ConflictingNarrator"] };
            }

            if (!match.IsAccepted || match.PositiveEvidence.Contains("AuthorMatch")
                || match.PositiveEvidence.Contains("AsinMatch")
                || book.Authors?.Any(name => !string.IsNullOrWhiteSpace(name)) != true)
            {
                return match;
            }

            return match with { IsAccepted = false, Confidence = 0, Conflicts = ["UnconfirmedAuthor"] };
        }

        public static async Task<List<QualityScore>> RankAutomaticAsync(
            Audiobook book, List<QualityScore> scores, IDownloadRepository repository)
        {
            var history = scores.Any(score => !score.IsRejected && ReleaseAvailability.IsTorrent(score.SearchResult))
                ? await repository.GetRecentAsync(100) : [];
            return RankEligible(book, scores, history ?? []).ToList();
        }

        public static IEnumerable<QualityScore> RankEligible(
            Audiobook book, IEnumerable<QualityScore> scores, IReadOnlyList<Download>? history = null)
        {
            var now = DateTimeOffset.UtcNow;
            return scores.Where(score => !score.IsRejected)
                .Select(score => (Score: score, Match: EvaluateAutomatic(book, score.SearchResult)))
                .Where(item => item.Match.IsAccepted)
                .Select(item =>
                {
                    var result = item.Score.SearchResult;
                    var availability = ReleaseAvailability.Assess(result, history ?? [], now);
                    var rank = item.Score.TotalScore + availability.Adjustment;
                    result.SelectionReason = $"Match {item.Match.Confidence}, quality {item.Score.TotalScore}, availability {availability.Adjustment:+0;-0;0}. {availability.Reason}";
                    return (item.Score, item.Match, Rank: rank);
                })
                .OrderBy(item => ReleaseAvailability.IsTorrent(item.Score.SearchResult) && item.Score.SearchResult.Seeders <= 0)
                .ThenByDescending(item => item.Match.PositiveEvidence.Contains("AsinMatch"))
                .ThenByDescending(item => item.Match.PositiveEvidence.Contains("NarratorMatch"))
                .ThenByDescending(item => item.Rank + item.Match.Confidence)
                .ThenByDescending(item => item.Match.Confidence)
                .ThenByDescending(item => ReleaseAvailability.IsTorrent(item.Score.SearchResult)
                    ? item.Score.SearchResult.Seeders ?? 0 : 0)
                .Select(item => item.Score);
        }
    }
}
