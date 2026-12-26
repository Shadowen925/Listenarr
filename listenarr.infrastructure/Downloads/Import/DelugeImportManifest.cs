using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Listenarr.Domain.Common;

namespace Listenarr.Infrastructure.Downloads.Import;

// Persist the client file list with the job so a later poll cannot delete a different payload.
internal sealed record DelugeImportManifest(string Client, string Torrent, int Book, List<DelugeImportFile> Files)
{
    internal const string Key = "DelugeImportManifestV1";

    internal static async Task<DelugeImportManifest> CaptureAsync(
        Download download, QueueItem item, CancellationToken ct)
    {
        var id = download.GetExternalId();
        if (string.IsNullOrWhiteSpace(id) || download.AudiobookId is not int book
            || !string.Equals(id, item.Id, StringComparison.OrdinalIgnoreCase)
            || item.IsStaleSnapshot || item.Status != "completed" || item.Progress != 100
            || item.SourceFiles is not { Count: > 0 } paths
            || item.ReportedFileSizes is not { } sizes || sizes.Count != paths.Count)
        {
            throw new InvalidOperationException("Waiting for Deluge to confirm 100% completion and the full file list.");
        }

        var files = new List<DelugeImportFile>();
        ValidateNumbering(paths);
        for (var i = 0; i < paths.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var path = paths[i];
            var info = new FileInfo(path);
            var audio = FileUtils.IsAudioFile(path);
            if (!Path.IsPathFullyQualified(path) || !info.Exists || info.LinkTarget != null
                || info.Length != sizes[i] || (audio && sizes[i] <= 0))
            {
                throw new InvalidOperationException($"Deluge file {i + 1} of {paths.Count} is missing, linked or has an unexpected size.");
            }
            await using var stream = info.OpenRead();
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
            files.Add(new(path, sizes[i], digest));
        }
        return new(download.DownloadClientId!, id, book, files);
    }

    // Only infer a track count from a consistent, explicit sequence, never from series numbers.
    internal static void ValidateNumbering(IEnumerable<string> paths)
    {
        var matches = paths.Where(FileUtils.IsAudioFile)
            .Select(path => Regex.Match(Path.GetFileNameWithoutExtension(path),
                @"(?:^|\s)(?:track\s+|part\s+)?([0-9]{1,5})\s+of\s+([0-9]{1,5})$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToList();
        if (matches.Count < 2 || matches.Any(m => !m.Success))
            return;
        var total = int.Parse(matches[0].Groups[2].Value);
        if (matches.Any(m => int.Parse(m.Groups[2].Value) != total))
            return;
        var numbers = matches.Select(m => int.Parse(m.Groups[1].Value)).ToHashSet();
        if (numbers.Count > 1 && (numbers.Count != total || numbers.Count != matches.Count
            || numbers.Min() != 1 || numbers.Max() != total))
            throw new InvalidOperationException($"Incomplete numbered audio sequence. Found {numbers.Count} distinct tracks for {total} parts.");
    }

    internal bool Matches(DelugeImportManifest current) =>
        Client == current.Client && Book == current.Book
        && string.Equals(Torrent, current.Torrent, StringComparison.OrdinalIgnoreCase)
        && Files.SequenceEqual(current.Files);

    internal static DelugeImportManifest? Read(DownloadProcessingJob job) =>
        job.TryGetJobDataString(Key, out var text)
            ? JsonSerializer.Deserialize<DelugeImportManifest>(text)
                ?? throw new InvalidOperationException("Missing Deluge import manifest.")
            : null;

    internal bool MatchesAudio(IEnumerable<string> digests)
    {
        var expected = Files.Where(f => FileUtils.IsAudioFile(f.Path)).Select(f => f.Sha256).ToList();
        return expected.Count > 0 && expected.Order(StringComparer.Ordinal)
            .SequenceEqual(digests.Order(StringComparer.Ordinal));
    }
}

internal sealed record DelugeImportFile(string Path, long Length, string Sha256);
