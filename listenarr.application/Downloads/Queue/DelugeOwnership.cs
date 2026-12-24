namespace Listenarr.Application.Downloads.Queue;

public static class DelugeOwnership
{
    public static HashSet<string> ConflictingIds(DownloadClientConfiguration client, IEnumerable<Download> downloads)
    {
        if (!string.Equals(client.Type, "deluge", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return downloads
            .Where(d => string.Equals(d.DownloadClientId, client.Id, StringComparison.OrdinalIgnoreCase)
                && d.AudiobookId.HasValue
                && d.Status is not (DownloadStatus.Moved or DownloadStatus.Failed)
                && !string.IsNullOrWhiteSpace(d.GetExternalId()))
            .GroupBy(d => d.GetExternalId()!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(d => d.AudiobookId).Distinct().Skip(1).Any())
            .SelectMany(group => group.Select(d => d.Id))
            .ToHashSet();
    }
}
