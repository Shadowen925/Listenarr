using Listenarr.Api.Features.Audiobookshelf;
using Listenarr.Application.Audiobookshelf.Contracts;
using Listenarr.Application.Audiobookshelf.Models;
using Listenarr.Tests.Builders;
using Listenarr.Tests.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Api.Features.Audiobookshelf;

[Trait("Name", nameof(Phase10RemovalIntegrationTests))]
[Trait("Category", "Audiobookshelf")]
public sealed class Phase10RemovalIntegrationTests : BaseTests
{
    [Fact]
    public async Task ReconcilePreservesPlaybackFilesAndUnrelatedBook()
    {
        var dir = FileService.GetTempDirectory("abs-removal");
        var config = FileService.GetTempDirectory("abs-config");
        var library = new AudiobookshelfLibrary(Guid.NewGuid().ToString(), "library", "book", ["/books"]);
        var root = new RootFolder { Id = 1, Path = dir, Name = "Books", AudiobookshelfLibraryId = library.Id };
        async Task<Audiobook> Add(string title)
        {
            var path = Path.Combine(dir, title);
            Directory.CreateDirectory(path);
            var book = await _audiobookRepository.AddAsync(new AudiobookBuilder().WithTitle(title).WithBasePath(path).Build());
            var source = Path.Combine(path, "part.m4b");
            await File.WriteAllTextAsync(source, "original");
            var file = AudiobookFile.CreateUnresolved(source);
            file.AudiobookId = book.Id;
            await _audiobookFileRepository.AddAsync(file);
            return book;
        }
        var a = await Add("a");
        var b = await Add("b");
        var item = new AudioListing(Guid.NewGuid(), "/books/a", null, 1);
        var other = new AudioListing(Guid.NewGuid(), "/books/b", null, 1);
        var client = new Mock<IAudiobookshelfClient>();
        var settings = new Mock<IConfigurationService>();
        settings.Setup(s => s.GetAudiobookshelfImportSettingsAsync(true)).ReturnsAsync(
            new AudiobookshelfImportConnectionSettings { Url = "https://example.test", ApiKey = "fixture" });
        client.Setup(c => c.GetLibrariesAsync("https://example.test", "fixture", default)).ReturnsAsync([library]);
        IReadOnlyList<AudioListing> listing = [item, other];
        client.Setup(c => c.GetRemovalInventoryAsync("https://example.test", "fixture", library.Id, default))
            .ReturnsAsync(() => listing);
        var absent = false;
        client.Setup(c => c.IsItemRemovedAsync("https://example.test", "fixture", item.ItemId, default))
            .ReturnsAsync(() => absent);
        var roots = new Mock<IRootFolderRepository>();
        roots.Setup(r => r.GetAllAsync()).ReturnsAsync([root]);
        var paths = new Mock<IApplicationPathService>();
        paths.SetupGet(p => p.ConfigRootPath).Returns(config);
        var active = new List<int> { a.Id };
        var downloads = new Mock<IDownloadRepository>();
        downloads.Setup(d => d.GetActiveAudiobookIdsAsync(It.IsAny<IEnumerable<DownloadStatus>>())).ReturnsAsync(() => active);
        using var provider = new ServiceCollection().AddSingleton<IFileSystem, LocalFileSystem>()
            .AddSingleton(settings.Object).AddSingleton(client.Object)
            .AddSingleton(roots.Object).AddSingleton(paths.Object).AddSingleton(downloads.Object)
            .AddSingleton(_audiobookRepository).AddSingleton(_provider.GetRequiredService<LibraryDeleteWorkflow>())
            .BuildServiceProvider();
        using var worker = new AudiobookshelfRemovalWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AudiobookshelfRemovalWorker>.Instance);
        Task Poll() => worker.CheckAsync(provider, CancellationToken.None);
        await Poll();
        Assert.False(File.Exists(Path.Combine(config, "audiobookshelf-removals.json")));
        await File.WriteAllTextAsync(Path.Combine(config, "audiobookshelf-removals.txt"), library.Id);
        await Poll();
        listing = [other];
        await Poll();
        await Poll();
        await Poll();
        Assert.NotNull(await _audiobookRepository.GetByIdSnapshotAsync(a.Id));
        absent = true;
        await Poll();
        await Poll();
        await Poll();
        Assert.NotNull(await _audiobookRepository.GetByIdSnapshotAsync(a.Id));
        active.Clear();
        await Poll();
        Assert.Null(await _audiobookRepository.GetByIdSnapshotAsync(a.Id));
        Assert.NotNull(await _audiobookRepository.GetByIdSnapshotAsync(b.Id));
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(dir, "a", "part.m4b")));
    }
}
