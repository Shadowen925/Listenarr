using System.Net;
using Listenarr.Tests.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Infrastructure.Search.Providers.Torznab;

[Trait("Name", "TorznabNewznabSearchProviderTests")]
[Trait("Category", "Search")]
public sealed class TorznabNewznabSearchProviderTests : BaseTests
{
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
