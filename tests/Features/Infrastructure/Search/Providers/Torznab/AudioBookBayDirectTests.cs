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

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task DirectCanRecoverBeforeJackett_AndProbesDoNotPostponeBackup()
    {
        var clock = new Clock();
        var count = 0;
        var direct = new AudioBookBayDirect(new Factory(request =>
            request.RequestUri!.Query.Contains("gift")
                ? new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                    """<div class="post"><div class="postTitle"><h2><a href="/abss/gift/">The Gift</a></h2></div></div>""")
                }
                : new(HttpStatusCode.ServiceUnavailable)), clock, NullLogger<AudioBookBayDirect>.Instance);
        using var http = new HttpClient(new DelegatingHandlerMock((_, _) =>
            Task.FromResult(++count == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<rss><channel><item><title>Backup</title><link>magnet:?xt=1</link></item></channel></rss>")
                })));
        var provider = new TorznabNewznabSearchProvider(http, NullLogger<TorznabNewznabSearchProvider>.Instance, direct: direct);
        var error = await Assert.ThrowsAsync<IndexerRouteTimeoutException>(() => provider.SearchAsync(Feed(), "One"));
        Assert.Equal(TimeSpan.FromMinutes(2), error.RetryAfter);
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Equal("The Gift", Assert.Single(await provider.SearchAsync(Feed(), "Gift")).Title);
        clock.Now = clock.Now.AddMinutes(2);
        error = await Assert.ThrowsAsync<IndexerRouteTimeoutException>(() => provider.SearchAsync(Feed(), "Two"));
        Assert.Equal(TimeSpan.FromMinutes(1), error.RetryAfter);
        Assert.Equal(1, count);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Equal("Backup", Assert.Single(await provider.SearchAsync(Feed(), "Three")).Title);
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData("Written by <a>O. Henry</a><br>Read by Jane Doe", "O. Henry", "Jane Doe")]
    [InlineData("Shared by O. Henry<br>Keywords: O. Henry", "", null)]
    [InlineData("Written by A. Writer<br>Written by B. Writer", "", null)]
    public async Task DirectSearch_UsesOnlyExplicitCredits(string content, string author, string? narrator)
    {
        var direct = new AudioBookBayDirect(new Factory(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent($"""
                <div class="post"><div class="postTitle"><h2><a href="/abss/gift/">The Gift</a></h2></div>
                <div class="postContent">{content}</div></div>
                """)
        }), TimeProvider.System, NullLogger<AudioBookBayDirect>.Instance);
        var result = Assert.Single((await direct.TrySearchAsync(Feed(), "Henry Gift", default))!);
        Assert.Equal(author, result.Artist);
        Assert.Equal(narrator, result.Narrator);
    }

    [Theory]
    [InlineData("gift", 200, "O. Henry")]
    [InlineData("other", 200, "")]
    [InlineData("gift", 503, "")]
    public async Task DirectSearch_DetailMustBelongToExactListing(string slug, int status, string author)
    {
        var calls = 0;
        var direct = new AudioBookBayDirect(new Factory(request =>
        {
            calls++;
            var search = request.RequestUri!.AbsolutePath == "/";
            return new(search ? HttpStatusCode.OK : (HttpStatusCode)status)
            {
                Content = new StringContent($"""
                    <div class="post"><div class="postTitle"><h2><a href="/abss/{(search ? "gift" : slug)}/">The Gift</a></h2></div>
                    <div class="postContent">{(search ? "MP3" : "Written by O. Henry")}</div></div>
                    """)
            };
        }), TimeProvider.System, NullLogger<AudioBookBayDirect>.Instance);
        var result = Assert.Single((await direct.TrySearchAsync(Feed(), "the gift", default))!);
        Assert.Equal(2, calls);
        Assert.Equal(author, result.Artist);
    }

    [Fact]
    public async Task CancellingBackupDoesNotPauseTheNextSearch()
    {
        using var cancel = new CancellationTokenSource();
        var direct = new AudioBookBayDirect(new Factory(_ => new(HttpStatusCode.ServiceUnavailable)),
            TimeProvider.System, NullLogger<AudioBookBayDirect>.Instance);
        using var http = new HttpClient(new DelegatingHandlerMock((_, ct) =>
        {
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<rss><channel><item><title>Backup</title><link>magnet:?xt=1</link></item></channel></rss>")
            });
        }));
        var provider = new TorznabNewznabSearchProvider(http, NullLogger<TorznabNewznabSearchProvider>.Instance, direct: direct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.SearchAsync(Feed(), "First", request: new SearchRequest().ForIndexer(cancel.Token)));
        Assert.Equal("Backup", Assert.Single(await provider.SearchAsync(Feed(), "Second")).Title);
    }

    [Fact]
    public async Task BackupDeadline_IsReportedAsTimeout()
    {
        using var http = new HttpClient(new DelegatingHandlerMock(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        }));
        var provider = new TorznabNewznabSearchProvider(http, NullLogger<TorznabNewznabSearchProvider>.Instance)
        { BackupTimeout = TimeSpan.FromMilliseconds(75) };
        await Assert.ThrowsAsync<TimeoutException>(() => provider.SearchAsync(Feed(), "Book"));
    }

    [Fact]
    public async Task Backup_UsesAuthorAttributeInsteadOfUploaderForTitleOnlyResult()
    {
        using var http = new HttpClient(new DelegatingHandlerMock((_, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new StringContent("""
                <rss xmlns:t="http://torznab.com/schemas/2015/feed"><channel><item>
                <title>The Gift</title><link>magnet:?xt=1</link><author>Uploader</author>
                <t:attr name="author" value="O. Henry"/></item></channel></rss>
                """)
        })));
        var provider = new TorznabNewznabSearchProvider(http, NullLogger<TorznabNewznabSearchProvider>.Instance);
        Assert.Equal("O. Henry", Assert.Single(await provider.SearchAsync(Feed(), "Book")).Artist);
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
