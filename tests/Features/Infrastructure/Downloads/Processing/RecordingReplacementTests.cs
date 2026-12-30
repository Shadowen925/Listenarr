namespace Listenarr.Tests.Features.Infrastructure.Downloads.Processing;

[Trait("Name", nameof(RecordingReplacementTests))]
[Trait("Category", "Infrastructure")]
public class RecordingReplacementTests : Listenarr.Tests.Common.BaseTests
{
    [Theory]
    [InlineData("Correct", 90, true)]
    [InlineData("Wrong", 90, false)]
    [InlineData("Correct", 35, false)]
    public async Task OnlyVerifiedEditionCanDisplaceOriginal(string narrator, int minutes, bool expected)
    {
        using var tmp = new TemporaryFolder();
        var path = Path.Combine(tmp.Path, "original.m4b");
        var source = Path.Combine(tmp.Path, "candidate.m4b");
        await File.WriteAllTextAsync(path, "original");
        await File.WriteAllTextAsync(source, "replacement");
        var book = new Audiobook { Id = 1, Title = "Example", Monitored = true, Authors = ["Writer"], Narrators = ["Correct"], Runtime = 90 };
        var row = AudiobookFile.CreateUnresolved(path);
        row.AudiobookId = 1;
        row.Size = new FileInfo(path).Length;
        using (var pin = PinnedAudiobookFileRegistrationLease.Open(path))
            row.ApplyPhysicalObjectIdentity(pin.PhysicalObjectIdentity, DateTime.UtcNow);
        var rows = new Mock<IAudiobookFileRepository>();
        rows.Setup(r => r.GetByAudiobookIdAsync(1, default)).ReturnsAsync([row]);
        var resolver = new Mock<IAudiobookFilePathIdentityResolver>();
        resolver.Setup(r => r.ResolveAsync(book, path, default)).ReturnsAsync(new AudiobookFilePathIdentity(
            path, default, default, default, tmp.Path, path, path, 1, PathIdentityState.Valid));
        var probe = new Mock<IFfmpegService>();
        probe.Setup(p => p.RunFfprobeAsync(It.IsAny<string>())).ReturnsAsync(new AudioMetadata
        {
            Title = "Example",
            Artist = "Writer",
            EmbeddedNarrator = narrator,
            Duration = TimeSpan.FromMinutes(minutes)
        });
        var service = new Mock<IAudiobookFileService>();
        service.Setup(s => s.RefreshPhysicalGenerationAsync(book, row.Id, row.PhysicalObjectIdentity,
            It.IsAny<IAudiobookFileRegistrationLease>(), "RecordingReplacement", default)).ReturnsAsync(true);
        using var provider = new ServiceCollection().AddSingleton(rows.Object).AddSingleton(resolver.Object)
            .AddSingleton(probe.Object).AddSingleton(service.Object).BuildServiceProvider();
        var version = RecordingSnapshot.FromFiles([row]).Version;
        var action = () => RecordingReplacement.PublishAsync(provider, book, version, [source], default);
        if (expected)
        {
            Assert.True((await action()).Success);
            Assert.Equal("original", File.ReadAllText(Assert.Single(Directory.GetFiles(tmp.Path, "*.previous"))));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(action);
            service.VerifyNoOtherCalls();
        }
        Assert.Equal(expected ? "replacement" : "original", File.ReadAllText(path));
        Assert.Equal("replacement", File.ReadAllText(source));
        Assert.Empty(Directory.GetFiles(tmp.Path, "*.pending"));
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("replacement-test-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
