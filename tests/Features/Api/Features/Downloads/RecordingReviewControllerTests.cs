using System.Text.Json;
using Listenarr.Tests.Common;
using Microsoft.AspNetCore.Mvc;

namespace Listenarr.Tests.Features.Api.Features.Downloads;

[Trait("Category", "Downloads")]
[Trait("Name", nameof(RecordingReviewControllerTests))]
public class RecordingReviewControllerTests : BaseTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("stale")]
    [InlineData("ambiguous")]
    [InlineData("incomplete")]
    [InlineData("newer")]
    [InlineData("no-key")]
    [InlineData("durable")]
    [InlineData("stage")]
    [InlineData("unseeded")]
    [InlineData("replaced")]
    public async Task RejectOnlyProvenImportAndExcludeReissuedArchiveId(string scenario)
    {
        var books = new Mock<IAudiobookRepository>();
        var files = new Mock<IAudiobookFileRepository>();
        var downloads = new Mock<IDownloadRepository>();
        var jobs = new Mock<IDownloadProcessingJobRepository>();
        var blocks = new Mock<IReleaseRejectionRepository>();
        var search = new Mock<ISearchService>();
        var book = new Audiobook { Id = 918, Asin = "B002V8LMF6", Title = "Hamlet", Authors = ["William Shakespeare"] };
        book.Monitored = true;
        book.QualityProfileId = 1;
        book.Narrators = ["Reader"];
        book.Runtime = 90;
        var file = AudiobookFile.CreateUnresolved("/books/Hamlet.m4b");
        file.Size = 1800;
        file.AudiobookId = 918;
        var version = RecordingSnapshot.Create(new[] { file }.AsQueryable().Select(RecordingSnapshot.Projection)).Version;
        books.Setup(x => x.GetByIdSnapshotAsync(918, default)).ReturnsAsync(book);
        files.Setup(x => x.GetByAudiobookIdAsync(918, default)).ReturnsAsync([file]);
        var old = new Download
        {
            Id = "old",
            AudiobookId = 918,
            LastImportedAt = DateTime.UtcNow,
            Title = book.Title,
            OriginalUrl = "https://archive.org/download/hamlet4/audio.m4b"
        };
        if (scenario == "newer") old.LastImportedAt = file.CreatedAt.AddDays(-1);
        if (scenario == "no-key") old.OriginalUrl = "";
        if (scenario is "durable" or "replaced")
            old.SetMetadata(RecordingSnapshot.ImportVersion, scenario == "durable" ? version : "different");
        downloads.Setup(x => x.GetByAudiobookIdAsync(918, default)).ReturnsAsync(
            scenario == "ambiguous" ? new List<Download> { old, old } : new List<Download> { old });
        var job = new DownloadProcessingJob { DownloadId = old.Id };
        job.SetCheckpoint("ImportCommitted");
        job.JobData["ImportedAudioOutputs"] = JsonSerializer.Serialize(new[]
        {
            new { file.Path, Length = scenario == "incomplete" ? 900 : 1800 }
        });
        jobs.Setup(x => x.GetByDownloadIdAsync(old.Id)).ReturnsAsync([job]);
        var rejected = new List<ReleaseRejection>();
        blocks.Setup(x => x.AddAsync(It.IsAny<ReleaseRejection>(), default))
            .Callback<ReleaseRejection, CancellationToken>((row, _) => rejected.Add(row)).ReturnsAsync(true);
        blocks.Setup(x => x.ListAsync(918, 1000, default)).ReturnsAsync(rejected);
        search.Setup(x => x.SearchIndexersAsync("Hamlet William Shakespeare", null, SearchSortBy.Seeders,
            SearchSortDirection.Descending, true, It.IsAny<SearchRequest>())).ReturnsAsync([
                new IndexerSearchResult { Id = "new-id", Artist = "William Shakespeare", Title = "Hamlet",
                    SourceLink = "https://archive.org/details/hamlet4" },
                new IndexerSearchResult { Id = "alternate", Artist = "William Shakespeare", Title = "Hamlet - William Shakespeare",
                    DownloadType = "Torrent", Seeders = scenario == "unseeded" ? 0 : 2,
                    MagnetLink = "magnet:?xt=urn:btih:1111111111111111111111111111111111111111",
                    SourceLink = "https://archive.org/details/hamlet5" }
            ]);
        var quality = new Mock<IQualityProfileService>();
        var config = new Mock<IConfigurationService>();
        var submit = new Mock<IDownloadService>();
        var profile = new QualityProfile();
        quality.Setup(x => x.GetByIdAsync(1)).ReturnsAsync(profile);
        quality.Setup(x => x.ScoreSearchResults(It.IsAny<List<SearchResult>>(), profile))
            .ReturnsAsync((List<SearchResult> results, QualityProfile _) =>
                results.Select(r => new QualityScore { SearchResult = r }).ToList());
        config.Setup(x => x.GetDownloadClientConfigurationsAsync()).ReturnsAsync(
            [new DownloadClientConfiguration { Id = "deluge", Type = "Deluge", IsEnabled = true }]);
        submit.Setup(x => x.SendToDownloadClientAsync(It.Is<TrustedDownloadCandidate>(
            c => c.ReplacementVersion == version && c.Title == "Hamlet - William Shakespeare"), "deluge", 918))
            .ReturnsAsync("staged");
        var controller = new RecordingReviewController(books.Object, files.Object, downloads.Object,
            jobs.Object, blocks.Object, search.Object, quality.Object, config.Object, submit.Object);
        var result = await controller.RejectAndSearch(new(918, book.Asin, scenario == "stale" ? "changed" : version, scenario is "stage" or "unseeded"), default);
        if (scenario is "stage" or "unseeded")
        {
            var value = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(scenario == "stage", value.TryGetProperty("staged", out var staged) && staged.GetBoolean());
            Assert.Equal(scenario == "stage" ? 1 : 0, submit.Invocations.Count);
        }
        else submit.VerifyNoOtherCalls();
        if (scenario is "durable" or "replaced") jobs.VerifyNoOtherCalls();
        if (scenario is "valid" or "durable" or "stage" or "unseeded")
        {
            Assert.Equal("id:archive.org/hamlet4", Assert.Single(rejected).ReleaseKey);
            var json = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal("Hamlet - William Shakespeare", Assert.Single(json.GetProperty("titles").EnumerateArray()).GetString());
        }
        else
        {
            Assert.IsType<ConflictObjectResult>(result);
            Assert.Empty(rejected);
            search.VerifyNoOtherCalls();
        }
    }
}
