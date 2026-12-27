using System.Net;
using Listenarr.Tests.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Infrastructure.Search.Providers.Torznab;

[Trait("Category", "Search")]
[Trait("Name", nameof(AudioBookBayDirectTests))]
public sealed class AudioBookBayDirectTests : BaseTests
{
    private static Indexer Feed() => new()
    {
        Id = 3,
        Name = "AudioBook Bay",
        Type = "Torrent",
        Implementation = "Torznab",
        ApiKey = "private-key",
        Url = "http://jackett/api/v2.0/indexers/audiobookbay/results/torznab/",
        AdditionalSettings = """{"audioBookBayDirectFirst":true}"""
    };

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new DelegatingHandlerMock((request, _) => Task.FromResult(respond(request))));
    }

    [Fact]
    public async Task DirectSearch_OnlyAllowsSiteListingsAndResolvesSelectedBook()
    {
        var direct = new AudioBookBayDirect(new Factory(request =>
        {
            Assert.Equal("audiobookbay.lu", request.RequestUri!.Host);
            Assert.DoesNotContain("private-key", request.RequestUri.ToString());
            if (request.RequestUri.AbsolutePath == "/")
            {
                Assert.Equal("?s=test+book&tt=1", request.RequestUri.Query);
            }
            var html = request.RequestUri.AbsolutePath == "/"
                ? """
                  <div class="post"><div class="postTitle"><h2><a href="/abss/example/">Test &amp; Book</a></h2></div>
                  <div class="postContent">Format: <b>MP3</b> / File Size: <b>10</b> MBs</div></div>
                  <div class="post"><div class="postTitle"><h2><a href="https://other.test/abss/bad/">Other</a></h2></div></div>
                  """
                : $"<table><tr><td>Info Hash:</td><td>{new string('a', 40)}</td></tr></table>";
            return new(HttpStatusCode.OK) { Content = new StringContent(html) };
        }), TimeProvider.System, NullLogger<AudioBookBayDirect>.Instance);
        using var http = new HttpClient(new DelegatingHandlerMock((_, _) => throw new InvalidOperationException()));
        var provider = new TorznabNewznabSearchProvider(http, NullLogger<TorznabNewznabSearchProvider>.Instance, direct: direct);
        var book = Assert.Single(await provider.SearchAsync(Feed(), "Test Book"));
        Assert.Equal("Test & Book", book.Title);
        Assert.True(book.Size > 0);
        Assert.Equal("MP3", book.Quality);
        Assert.Null(book.Seeders);
        Assert.Equal("magnet:?xt=urn:btih:" + new string('a', 40), await direct.ResolveAsync(book.TorrentUrl, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => direct.ResolveAsync("https://other.test/abss/example/", default));
    }

    [Theory]
    [InlineData(404, true, 1)]
    [InlineData(200, true, 2)]
    [InlineData(200, false, 0)]
    public async Task UnavailableEmptyOrDisabled_UsesJackett(int status, bool enabled, int expected)
    {
        var count = 0;
        var direct = new AudioBookBayDirect(new Factory(_ =>
        {
            count++;
            return new((HttpStatusCode)status) { Content = new StringContent("<html></html>") };
        }), TimeProvider.System, NullLogger<AudioBookBayDirect>.Instance);
        using var http = new HttpClient(new DelegatingHandlerMock((request, _) =>
        {
            Assert.Equal("jackett", request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<rss><channel><item><title>Backup</title><link>magnet:?xt=1</link></item></channel></rss>")
            });
        }));
        var feed = Feed();
        if (!enabled) feed.AdditionalSettings = null;
        var provider = new TorznabNewznabSearchProvider(http, NullLogger<TorznabNewznabSearchProvider>.Instance, direct: direct);
        Assert.Equal("Backup", Assert.Single(await provider.SearchAsync(feed, "One")).Title);
        Assert.Equal("Backup", Assert.Single(await provider.SearchAsync(feed, "Two")).Title);
        Assert.Equal(expected, count);
    }
}
