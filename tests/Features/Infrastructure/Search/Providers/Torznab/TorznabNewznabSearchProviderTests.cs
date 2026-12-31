using System.Net;
using Listenarr.Tests.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Infrastructure.Search.Providers.Torznab;

[Trait("Name", "TorznabNewznabSearchProviderTests")]
[Trait("Category", "Search")]
public sealed class TorznabNewznabSearchProviderTests : BaseTests
{
    [Theory]
    [InlineData("120", 120)]
    [InlineData("Thu, 31 Dec 2026 10:00:00 GMT", 3600)]
    [InlineData(null, 300)]
    [InlineData("0", 300)]
    [InlineData("999999", 86400)]
    public async Task RateLimit_RespectsServerRetryWindow(string? header, int seconds)
    {
        using var http = new HttpClient(new DelegatingHandlerMock((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.Date = new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero);
            if (header != null)
                response.Headers.Add("Retry-After", header);
            return Task.FromResult(response);
        }));
        var provider = new TorznabNewznabSearchProvider(http, NullLogger<TorznabNewznabSearchProvider>.Instance);
        var feed = new Indexer { Name = "Test", Implementation = "Newznab", Url = "https://indexer.example/api", Categories = "3030" };
        var error = await Assert.ThrowsAsync<IndexerRateLimitException>(() => provider.SearchAsync(feed, "Book"));
        Assert.Equal(TimeSpan.FromSeconds(seconds), error.RetryAfter);
    }

    [Theory]
    [InlineData("Torznab", "3030", "3000", "3030", 2)]
    [InlineData("Torznab", "3030", null, "3030", 2)]
    [InlineData("Torznab", "", "3000", "3000", 5)]
    [InlineData("Newznab", "3030", "3000", "3030", 2)]
    [InlineData("Newznab", "3030", null, "3030", 2)]
    [InlineData("Newznab", "3030,3040", "3000", "3000", 5)]
    public async Task SearchAsync_RespectsAudiobookOnlyFeed(string implementation, string configured, string? requested, string expected, int count)
    {
        const string xml = """
            <rss xmlns:torznab="http://torznab.com/schemas/2015/feed" xmlns:newznab="http://www.newznab.com/DTD/2010/feeds/attributes/"><channel>
              <item><title>Mixed</title><category>3000</category><torznab:attr name="category" value="3030"/><link>magnet:?xt=1</link></item>
              <item><title>Attribute</title><newznab:attr name="category" value="3000"/><newznab:attr name="category" value="3030"/><link>magnet:?xt=2</link></item>
              <item><title>Music</title><category>3000</category><link>magnet:?xt=3</link></item>
              <item><title>Film</title><category>2000</category><link>magnet:?xt=4</link></item>
              <item><title>Unknown</title><link>magnet:?xt=5</link></item>
            </channel></rss>
            """;
        using var http = new HttpClient(new DelegatingHandlerMock((request, _) =>
        {
            Assert.Contains($"cat={expected}", request.RequestUri!.Query.Split('?', '&'));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml) });
        }));
        var provider = new TorznabNewznabSearchProvider(http, NullLogger<TorznabNewznabSearchProvider>.Instance);
        var indexer = new Indexer { Name = "Test", Implementation = implementation, Url = "https://indexer.example/api", Categories = configured };
        var results = await provider.SearchAsync(indexer, "Book", requested);
        Assert.Equal(count, results.Count);
        Assert.Equal(new[] { "Mixed", "Attribute" }, results.Where(r => r.Category == "3030").Select(r => r.Title));
    }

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
