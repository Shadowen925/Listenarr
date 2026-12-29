using Listenarr.Tests.Common;
using Listenarr.Api.Features.Audiobookshelf;
using Listenarr.Application.Audiobookshelf.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Api.Features.Audiobookshelf;

[Trait("Name", nameof(AudiobookshelfRemovalTests))]
[Trait("Category", "Audiobookshelf")]
public sealed class AudiobookshelfRemovalTests : BaseTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "removal-test"));
    private static readonly AudiobookshelfLibrary Library = new("library", "Books", "book", ["/books"]);
    private static readonly AudioListing Listing = new(Guid.NewGuid(), "/books/story", "B000000001", 1);

    private static Audiobook Book() => new()
    {
        Id = 5,
        Asin = Listing.Asin,
        BasePath = Path.Combine(Root, "story"),
        Files = [new AudiobookFile { Id = 12 }]
    };

    [Fact]
    public void OnlyPreviouslyMatchedRecordCanBeRemovedAfterThreeChecks()
    {
        var book = Book();
        var baseline = AudiobookshelfRemovalWorker.Compare([Listing], Library, Root, [book], []);
        Assert.Empty(baseline.Absent);
        var link = Assert.Single(baseline.Current);
        Assert.Empty(AudiobookshelfRemovalWorker.Compare([], Library, Root, [book], []).Absent);
        var removed = AudiobookshelfRemovalWorker.Compare([], Library, Root, [book], baseline.Current);
        Assert.Equal(link, Assert.Single(removed.Absent));
        using var worker = new AudiobookshelfRemovalWorker(Mock.Of<IServiceScopeFactory>(),
            NullLogger<AudiobookshelfRemovalWorker>.Instance);
        Assert.False(worker.Confirm(removed.Absent));
        Assert.False(worker.Confirm([link, link with { BookId = 99 }]));
        Assert.False(worker.Confirm(removed.Absent));
        Assert.False(worker.Confirm([]));
        Assert.False(worker.Confirm(removed.Absent));
        Assert.False(worker.Confirm(removed.Absent));
        Assert.True(worker.Confirm(removed.Absent));
        Assert.False(worker.Confirm([link with { ItemId = Guid.NewGuid() }]));
    }

    [Fact]
    public void MissingAudioMovedPathsDuplicateRecordsAndReimportsArePreserved()
    {
        var book = Book();
        var baseline = AudiobookshelfRemovalWorker.Compare([Listing], Library, Root, [book], []).Current;
        var second = Listing with { ItemId = Guid.NewGuid() };
        foreach (var item in new[]
                 {
                     Listing with { Tracks = 0 },
                     Listing with { Path = "/books/moved" },
                     second,
                     second with { Asin = "B000000002" },
                     second with { Path = "/books/reindexed" }
                 })
        {
            Assert.Empty(AudiobookshelfRemovalWorker.Compare([item], Library, Root, [book], baseline).Absent);
        }

        Assert.Empty(AudiobookshelfRemovalWorker.Compare([Listing, second], Library, Root, [book], []).Current);
        Assert.Empty(AudiobookshelfRemovalWorker.Compare([Listing], Library, Root, [book, Book()], []).Current);
        book.Files = [new AudiobookFile { Id = 13 }];
        Assert.Empty(AudiobookshelfRemovalWorker.Compare([], Library, Root, [book], baseline).Absent);
        Assert.Throws<InvalidDataException>(() => AudiobookshelfRemovalWorker.Compare(
            [Listing with { Path = "/elsewhere/book" }], Library, Root, [book], baseline));
    }
}
