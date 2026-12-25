using System.Net;
using Listenarr.Tests.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Infrastructure.Search.Providers.Torznab;

[Trait("Name", "TorznabNewznabSearchProviderTests")]
[Trait("Category", "Search")]
public sealed class TorznabNewznabSearchProviderTests : BaseTests
{
    [Fact]
    public async Task ConcurrentSearches_ShareOnlyIdenticalRequestsAndDoNotCacheTheResponse()
    {
        var calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new DelegatingHandlerMock(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<rss><channel></channel></rss>") };
        }));
        var shared = new TorznabRequests();
        TorznabNewznabSearchProvider Create() => new(http, NullLogger<TorznabNewznabSearchProvider>.Instance, shared);
        var indexer = new Indexer { Name = "Test", Implementation = "Torznab", Url = "https://indexer.example/api" };
        var first = Create().SearchAsync(indexer, "Book");
        var second = Create().SearchAsync(indexer, "Book");
        var other = Create().SearchAsync(indexer, "Book Two");
        Assert.Equal(2, calls);
        release.SetResult();
        await Task.WhenAll(first, second, other);
        Assert.NotSame(await first, await second);
        await Create().SearchAsync(indexer, "Book");
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task CancelledWaiter_DoesNotCancelOriginalRequest()
    {
        var requests = new TorznabRequests();
        using var stop = new CancellationTokenSource();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = requests.FetchAsync("feed", () => reply.Task, CancellationToken.None);
        var waiting = requests.FetchAsync("feed", () => throw new InvalidOperationException(), stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        reply.SetResult("ready");
        Assert.Equal("ready", await original);
    }

    [Theory]
    [InlineData("<error code='100' description='secret'/>")]
    [InlineData("<html><body>Gateway error</body></html>")]
    [InlineData("<rss>broken")]
    public async Task SearchAsync_InvalidFeedIsNotAnEmptyResult(string body)
    {
        using var http = new HttpClient(new DelegatingHandlerMock((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) })));
        var provider = new Listenarr.Infrastructure.Search.Providers.Torznab.TorznabNewznabSearchProvider(
            http, NullLogger<Listenarr.Infrastructure.Search.Providers.Torznab.TorznabNewznabSearchProvider>.Instance);
        var indexer = new Indexer { Name = "Test", Implementation = "Torznab", Url = "https://indexer.example/api" };

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => provider.SearchAsync(indexer, "Book"));

        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public async Task SearchAsync_HttpFailure_ThrowsWithoutExposingApiKey()
    {
        const string apiKey = "secret-api-key";
        var handler = new DelegatingHandlerMock((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        var provider = new Listenarr.Infrastructure.Search.Providers.Torznab.TorznabNewznabSearchProvider(
            new HttpClient(handler),
            NullLogger<Listenarr.Infrastructure.Search.Providers.Torznab.TorznabNewznabSearchProvider>.Instance);
        var indexer = new Indexer
        {
            Name = "Private indexer",
            Type = "Torznab",
            Implementation = "Torznab",
            Url = "https://indexer.example/api",
            ApiKey = apiKey
        };

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => provider.SearchAsync(indexer, "Book"));

        Assert.Equal(HttpStatusCode.Forbidden, exception.StatusCode);
        Assert.DoesNotContain(apiKey, exception.ToString(), StringComparison.Ordinal);
    }
}
