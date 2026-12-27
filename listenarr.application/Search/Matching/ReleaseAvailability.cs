using System.Globalization;
using Listenarr.Application.Downloads.Stalls;

namespace Listenarr.Application.Search.Matching;

// Separate from profile scoring so a popularity bonus never rescues a rejected release.
internal readonly record struct ReleaseAvailability(int Adjustment, string Reason)
{
    internal static bool IsTorrent(SearchResult result) =>
        string.Equals(result.DownloadType, "Torrent", StringComparison.OrdinalIgnoreCase);

    // Jackett reports a constant one seeder for AudioBook Bay, not measured swarm data.
    private static bool Placeholder(SearchResult result) => result.Seeders == 1
        && result.Source?.Replace(" ", "").Contains("audiobookbay", StringComparison.OrdinalIgnoreCase) == true;

    internal static ReleaseAvailability Assess(SearchResult result, IEnumerable<Download> history, DateTimeOffset now)
    {
        if (!IsTorrent(result))
        {
            return new(0, "Seeder counts do not apply.");
        }

        var seeds = Placeholder(result) ? null : result.Seeders;
        var adjustment = seeds switch
        {
            <= 0 => -50,
            null => -22,
            1 => -16,
            2 => -6,
            _ => 0
        };
        var reason = seeds switch
        {
            null => Placeholder(result) ? "AudioBook Bay seeder count is a placeholder." : "Seeder count unavailable.",
            1 => "1 reported seeder.",
            _ => $"{seeds} reported seeders."
        };

        // The quality profile already scores age. Penalize only weak, older swarms here.
        if (seeds is null or 1 or 2
            && DateTimeOffset.TryParse(result.PublishedDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var published)
            && now - published > TimeSpan.FromDays(365))
        {
            adjustment -= 4;
            reason += " Low or unknown availability after a year.";
        }

        var moved = 0;
        var stalled = 0;
        foreach (var download in history)
        {
            if (string.IsNullOrWhiteSpace(result.Source)
                || !string.Equals(download.GetMetadataString("Source"), result.Source, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(download.GetMetadataString("DownloadType"), "Torrent", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (download.Status == DownloadStatus.Moved)
            {
                moved++;
            }
            else if (download.GetMetadataString(StallMetadataKeys.ReplacementState) == "Submitted"
                || (download.Status == DownloadStatus.Downloading && StallTracker.GetState(download) == nameof(StallVerdict.Stalled)))
            {
                stalled++;
            }
        }

        // Ignore generic client failures and import errors. Small samples are noisy.
        if (moved + stalled >= 3)
        {
            adjustment += Math.Clamp((moved - stalled) * 2, -6, 6);
            reason += $" Recent source history includes {moved} imported and {stalled} stalled or replaced.";
        }

        return new(adjustment, reason);
    }
}
