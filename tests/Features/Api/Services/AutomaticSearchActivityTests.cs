using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Api.Services;

[Trait("Name", nameof(AutomaticSearchActivityTests))]
[Trait("Category", "BackgroundWorkers")]
public sealed class AutomaticSearchActivityTests : Listenarr.Tests.Common.BaseTests
{
    [Fact]
    public async Task ReconnectAndOverlappingSearchesKeepOnlyRunningBooks()
    {
        var hub = new Mock<IHubContext<DownloadHub>>();
        var all = new Mock<IClientProxy>();
        var caller = new Mock<IClientProxy>();
        hub.SetupGet(h => h.Clients.All).Returns(all.Object);
        var activity = new AutomaticSearchActivity(hub.Object, NullLogger<AutomaticSearchActivity>.Instance);
        var first = await activity.StartAsync(917);
        var second = await activity.StartAsync(917);
        await first.DisposeAsync();
        await first.DisposeAsync();
        await activity.SendCurrentAsync(caller.Object);
        var current = Read(caller.Invocations.Single());
        Assert.Equal([917], current.AudiobookIds);
        second.Queued = true;
        await second.DisposeAsync();
        var last = Read(all.Invocations.Last());
        Assert.Empty(last.AudiobookIds);
        Assert.Equal(917, last.QueuedId);
        Assert.True(last.Revision > current.Revision);
        await activity.SendCurrentAsync(caller.Object);
        Assert.Null(Read(caller.Invocations.Last()).QueuedId);
    }

    [Fact]
    public async Task FailedBroadcastAndCancelledSearchDoNotLeaveStaleActivity()
    {
        var hub = new Mock<IHubContext<DownloadHub>>();
        var client = new Mock<IClientProxy>();
        hub.SetupGet(h => h.Clients.All).Returns(client.Object);
        client.Setup(c => c.SendCoreAsync("AutomaticSearchActivity", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException());
        var activity = new AutomaticSearchActivity(hub.Object, NullLogger<AutomaticSearchActivity>.Instance);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await using var search = await activity.StartAsync(7);
            throw new OperationCanceledException();
        });
        Assert.Empty(Read(client.Invocations.Last()).AudiobookIds);
    }

    private static AutomaticSearchActivity.Snapshot Read(Moq.IInvocation call) =>
        Assert.IsType<AutomaticSearchActivity.Snapshot>(((object?[])call.Arguments[1]!)[0]);
}
