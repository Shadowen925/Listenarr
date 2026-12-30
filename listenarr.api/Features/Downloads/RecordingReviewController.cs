using System.Text.Json;
using Listenarr.Application.Downloads.Stalls;
using Listenarr.Application.Search.Matching;
using Microsoft.AspNetCore.Mvc;

namespace Listenarr.Api.Features.Downloads;

[ApiController]
[Route("api/v{version:apiVersion}/download/recording-review")]
public sealed class RecordingReviewController(
    IAudiobookRepository books, IAudiobookFileRepository files, IDownloadRepository downloads,
    IDownloadProcessingJobRepository jobs, IReleaseRejectionRepository rejections, ISearchService search,
    IQualityProfileService? quality = null, IConfigurationService? configuration = null,
    IDownloadService? submit = null) : ControllerBase
{
    public sealed record Review(int AudiobookId, string Asin, string Version, bool Stage = false);
    public sealed record Output(string Path, long Length);

    private static bool SameOutputs(string proof, IReadOnlyList<AudiobookFile> tracks)
    {
        try
        {
            var outputs = JsonSerializer.Deserialize<Output[]>(proof, JsonSerializerOptions.Web);
            return outputs is { Length: > 0 } && outputs.Length == tracks.Count
                && outputs.All(x => x != null && !string.IsNullOrWhiteSpace(x.Path) && x.Length > 0)
                && outputs.Select(x => x.Path).Distinct(StringComparer.Ordinal).Count() == outputs.Length
                && outputs.OrderBy(x => x.Path, StringComparer.Ordinal).SequenceEqual(
                    tracks.Select(f => new Output(f.Path ?? "", f.Size ?? 0)).OrderBy(x => x.Path, StringComparer.Ordinal));
        }
        catch (JsonException) { return false; }
    }

    // Older workers only request suggestions. Staging must be explicitly requested.
    [HttpPost]
    public async Task<ActionResult> RejectAndSearch([FromBody] Review review, CancellationToken ct)
    {
        var book = await books.GetByIdSnapshotAsync(review.AudiobookId, ct);
        if (book == null || string.IsNullOrWhiteSpace(book.Asin) ||
            !string.Equals(book.Asin, review.Asin, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { code = "changed" });

        var tracks = await files.GetByAudiobookIdAsync(book.Id, ct);
        if (tracks.Count == 0 || RecordingSnapshot.FromFiles(tracks).Version != review.Version)
            return Conflict(new { code = "changed" });

        var matches = new List<Download>();
        foreach (var download in await downloads.GetByAudiobookIdAsync(book.Id, ct))
        {
            if (!download.LastImportedAt.HasValue) continue;
            if (download.GetMetadataString(RecordingSnapshot.ImportVersion) is { Length: > 0 } version)
            {
                if (version == review.Version) matches.Add(download);
                continue;
            }
            // Older imports have only path/length evidence. Never attribute a newer registration to them.
            if (tracks.Any(f => f.CreatedAt > download.LastImportedAt.Value)) continue;
            var imports = await jobs.GetByDownloadIdAsync(download.Id);
            if (imports.Any(j => j.HasCheckpoint("ImportCommitted")
                && j.TryGetJobDataString("ImportedAudioOutputs", out var proof) && SameOutputs(proof, tracks)))
                matches.Add(download);
        }
        if (matches.Count != 1) return Conflict(new { code = "unidentified" });
        var rejected = matches.Single();
        var keys = ReleaseRejectionSet.ArchiveKey(rejected.OriginalUrl) is { } archive
            ? new[] { archive }
            : ReleaseRejectionSet.GetDownloadReleaseKeys(rejected)
                .Where(k => !k.StartsWith("title:", StringComparison.Ordinal) && !k.Contains("://", StringComparison.Ordinal))
                .ToArray();
        if (keys.Length == 0) return Conflict(new { code = "unidentified" });
        if (RecordingSnapshot.FromFiles(await files.GetByAudiobookIdAsync(book.Id, ct)).Version != review.Version)
            return Conflict(new { code = "changed" });
        foreach (var key in keys)
            await rejections.AddAsync(new ReleaseRejection
            {
                AudiobookId = book.Id,
                ReleaseKey = key,
                ReleaseTitle = rejected.Title,
                Reason = "Incorrect recording",
                Source = "Bookroom"
            }, ct);

        var excluded = await ReleaseRejectionSet.LoadAsync(rejections, book.Id, ct);
        foreach (var key in keys) excluded.AddKey(key);
        var query = (book.Title + " " + book.Authors?.FirstOrDefault()).Trim();
        var results = await search.SearchIndexersAsync(query, isAutomaticSearch: true,
            request: new Listenarr.Application.Search.Core.SearchRequest { StallRecoveryToken = ct });
        var alternatives = results.Select(SearchResultConverters.ToSearchResult)
            .Where(r => !excluded.Matches(r) && !string.IsNullOrWhiteSpace(r.Title)
                && AudiobookSearchResultMatcher.EvaluateAutomatic(book, r).IsAccepted)
            .ToList();
        var titles = alternatives.Select(r => r.Title).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        if (review.Stage && tracks.Count == 1 && book.Monitored && book.Runtime > 0
            && book.Narrators?.Count > 0 && book.QualityProfileId is int profileId
            && quality != null && configuration != null && submit != null
            && await quality.GetByIdAsync(profileId) is { } profile)
        {
            var client = (await configuration.GetDownloadClientConfigurationsAsync())
                .FirstOrDefault(c => c.IsEnabled && string.Equals(c.Type, "deluge", StringComparison.OrdinalIgnoreCase));
            var scored = await quality.ScoreSearchResults(alternatives, profile);
            var ranked = await AudiobookSearchResultMatcher.RankAutomaticAsync(book, scored, downloads);
            foreach (var choice in ranked.Where(s => !s.IsRejected && s.SearchResult.Seeders > 0))
            {
                if (client == null) break;
                var candidate = TrustedDownloadCandidateFactory.Create(choice.SearchResult);
                if (candidate.SourceDescriptor.Protocol != DownloadProtocol.Torrent) continue;
                if (RecordingSnapshot.FromFiles(await files.GetByAudiobookIdAsync(book.Id, ct)).Version != review.Version)
                    return Conflict(new { code = "changed" });
                var id = await submit.SendToDownloadClientAsync(candidate with { ReplacementVersion = review.Version }, client.Id, book.Id);
                return Ok(new { titles, staged = !string.IsNullOrWhiteSpace(id) });
            }
        }
        return Ok(new { titles });
    }
}
