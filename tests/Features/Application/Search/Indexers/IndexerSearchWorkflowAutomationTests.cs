using Microsoft.Extensions.Logging.Abstractions;
using Listenarr.Tests.Common;

namespace Listenarr.Tests.Features.Application.Search.Indexers;

[Trait("Name", nameof(IndexerSearchWorkflowAutomationTests))]
[Trait("Category", "Application")]
public sealed class IndexerSearchWorkflowAutomationTests : BaseTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchIndexersAsync_WithoutConfiguredIndexers_ReturnsNoSyntheticReleases(bool automatic)
    {
        var repository = new Mock<IIndexerRepository>();
        repository.Setup(value => value.GetEnabledAsync(automatic, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var workflow = CreateWorkflow(repository.Object, []);

        var results = await workflow.SearchIndexersAsync("Book", isAutomaticSearch: automatic);

        Assert.Empty(results);
    }

    [Fact]
    public async Task SearchIndexersAsync_AutomaticSearchWhenEveryIndexerFails_ThrowsForRetryDiagnostics()
    {
        var repository = new Mock<IIndexerRepository>();
        repository.Setup(value => value.GetEnabledAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Indexer { Name = "Offline", Implementation = "Torznab", IsEnabled = true }]);

        var provider = new Mock<IIndexerSearchProvider>();
        provider.SetupGet(value => value.IndexerType).Returns("Torznab");
        provider.Setup(value => value.SearchAsync(
                It.IsAny<Indexer>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<SearchRequest?>()))
            .ThrowsAsync(new HttpRequestException("Indexer unavailable"));
        var workflow = CreateWorkflow(repository.Object, [provider.Object]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => workflow.SearchIndexersAsync("Book", isAutomaticSearch: true));

        Assert.Contains("All 1 enabled indexer", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchIndexersWithDiagnosticsAsync_ReportsUnsupportedImplementationAsFailure()
    {
        var repository = new Mock<IIndexerRepository>();
        repository.Setup(value => value.GetEnabledAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Indexer { Name = "Prowlarr Custom", Implementation = "Custom", IsEnabled = true }]);
        var workflow = CreateWorkflow(repository.Object, []);

        var response = await workflow.SearchIndexersWithDiagnosticsAsync("Book", isAutomaticSearch: true);

        Assert.Empty(response.Results);
        var outcome = Assert.Single(response.IndexerOutcomes);
        Assert.Equal("Failed", outcome.Status);
        Assert.Equal("UnsupportedIndexerImplementation", outcome.FailureReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchIndexersWithDiagnosticsAsync_PreservesPartialIndexerFailure(bool timeout)
    {
        var repository = new Mock<IIndexerRepository>();
        repository.Setup(value => value.GetEnabledAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Indexer { Name = "Available", Implementation = "Torznab", IsEnabled = true },
                new Indexer { Name = "Offline", Implementation = "Newznab", IsEnabled = true }
            ]);

        var provider = new Mock<IIndexerSearchProvider>();
        provider.SetupGet(value => value.IndexerType).Returns("Torznab");
        provider.Setup(value => value.SearchAsync(
                It.Is<Indexer>(indexer => indexer.Name == "Available"),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<SearchRequest?>()))
            .ReturnsAsync([new IndexerSearchResult { Title = "Book" }]);
        provider.Setup(value => value.SearchAsync(
                It.Is<Indexer>(indexer => indexer.Name == "Offline"),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<SearchRequest?>()))
            .ThrowsAsync(timeout
                ? new TaskCanceledException("HTTP timeout", new TimeoutException())
                : new HttpRequestException("Indexer unavailable"));
        var workflow = CreateWorkflow(repository.Object, [provider.Object]);

        var response = await workflow.SearchIndexersWithDiagnosticsAsync("Book", isAutomaticSearch: true);

        Assert.Equal("Book", Assert.Single(response.Results).Title);
        Assert.Equal(2, response.IndexerOutcomes.Count);
        Assert.Contains(response.IndexerOutcomes, outcome =>
            outcome.IndexerName == "Available" && outcome.Status == "Succeeded");
        Assert.Contains(response.IndexerOutcomes, outcome =>
            outcome.IndexerName == "Offline" && outcome.Status == "Failed"
            && outcome.FailureReason == (timeout ? "IndexerTimeout" : "HttpRequestException"));
    }

    [Fact]
    public async Task ManualSearch_UnavailableIsDistinctFromNoResultsAndSharesAutomaticCooldown()
    {
        var repository = new Mock<IIndexerRepository>();
        var indexer = new Indexer { Id = 10, IsEnabled = true, Implementation = "Torznab" };
        repository.Setup(r => r.GetEnabledAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync([indexer]);
        repository.Setup(r => r.GetByIdAsync(10, It.IsAny<CancellationToken>())).ReturnsAsync(indexer);
        var provider = new Mock<IIndexerSearchProvider>();
        provider.SetupGet(p => p.IndexerType).Returns("Torznab");
        provider.Setup(p => p.SearchAsync(It.IsAny<Indexer>(), It.IsAny<string>(), null, It.IsAny<SearchRequest?>()))
            .ThrowsAsync(new HttpRequestException("private info"));
        var health = new IndexerSearchHealth(TimeProvider.System);
        var workflow = CreateWorkflow(repository.Object, [provider.Object], health);

        await Assert.ThrowsAsync<IndexerUnavailableException>(() => workflow.SearchIndexersAsync("Book"));
        await Assert.ThrowsAsync<IndexerUnavailableException>(() => workflow.SearchIndexerResultsAsync("10", "Book"));
        Assert.NotNull(Assert.Single(health.Snapshot()).RetryAt);
        await Assert.ThrowsAsync<IndexerUnavailableException>(() => workflow.SearchByApiAsync("10", "Book"));
        provider.Verify(p => p.SearchAsync(It.IsAny<Indexer>(), It.IsAny<string>(), null, It.IsAny<SearchRequest?>()), Times.Exactly(2));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false, "HTTP 503", 2)]
    [InlineData(true, "HTTP 429", 60)]
    public async Task ProviderRetryWindow_AppliesAcrossScopes(bool rateLimited, string reason, int minutes)
    {
        var clock = new Clock();
        var health = new IndexerSearchHealth(clock);
        var repository = new Mock<IIndexerRepository>();
        repository.Setup(r => r.GetEnabledAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Indexer { Id = 42, Name = "Jackett", Implementation = "Torznab" }]);
        var provider = new Mock<IIndexerSearchProvider>();
        provider.SetupGet(p => p.IndexerType).Returns("Torznab");
        provider.Setup(p => p.SearchAsync(It.IsAny<Indexer>(), It.IsAny<string>(), null, It.IsAny<SearchRequest?>()))
            .ThrowsAsync(rateLimited
                ? new IndexerRateLimitException(TimeSpan.FromHours(1))
                : new IndexerRouteTimeoutException(TimeSpan.FromMinutes(2),
                new HttpRequestException("private data", null, System.Net.HttpStatusCode.ServiceUnavailable)));
        Task<IndexerSearchBatch> Search(bool automatic = true) => CreateWorkflow(repository.Object, [provider.Object], health)
            .SearchIndexersWithDiagnosticsAsync("Book", isAutomaticSearch: automatic);

        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(reason, (await Search(automatic: false)).IndexerOutcomes.Single().FailureReason);
            Assert.Equal(clock.Now.AddMinutes(minutes), Assert.Single(health.Snapshot()).RetryAt);
            Assert.Equal("IndexerCoolingDown", (await Search()).IndexerOutcomes.Single().FailureReason);
            clock.Now = clock.Now.AddMinutes(minutes);
        }
    }

    [Fact]
    public async Task Cooldown_SharesFailuresAcrossScopesAndAllowsOnlyOneRecoveryProbe()
    {
        var clock = new Clock();
        var health = new IndexerSearchHealth(clock);
        var repository = new Mock<IIndexerRepository>();
        repository.Setup(r => r.GetEnabledAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Indexer { Id = 42, Name = "Jackett", Implementation = "Torznab" }]);
        var provider = new Mock<IIndexerSearchProvider>();
        provider.SetupGet(p => p.IndexerType).Returns("Torznab");
        var probe = new TaskCompletionSource<List<IndexerSearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.SetupSequence(p => p.SearchAsync(It.IsAny<Indexer>(), It.IsAny<string>(), null, It.IsAny<SearchRequest?>()))
            .ThrowsAsync(new HttpRequestException("private data"))
            .ThrowsAsync(new HttpRequestException("private data"))
            .Returns(probe.Task);
        Task<IndexerSearchBatch> Search() => CreateWorkflow(repository.Object, [provider.Object], health)
            .SearchIndexersWithDiagnosticsAsync("Book", isAutomaticSearch: true);

        await Search();
        await Search();
        Assert.Equal("IndexerCoolingDown", (await Search()).IndexerOutcomes.Single().FailureReason);
        var paused = Assert.Single(health.Snapshot());
        Assert.Equal(clock.Now.AddMinutes(5), paused.RetryAt);
        Assert.Equal("HttpRequestException", paused.LastFailure);
        clock.Now = clock.Now.AddMinutes(5);
        var pending = Search();
        Assert.Equal("IndexerCoolingDown", (await Search()).IndexerOutcomes.Single().FailureReason);
        probe.SetResult([]);
        Assert.Equal("Succeeded", (await pending).IndexerOutcomes.Single().Status);
        var healthy = Assert.Single(health.Snapshot());
        Assert.Null(healthy.RetryAt);
        Assert.Equal(0, healthy.LastResultCount);
        Assert.Equal(0, healthy.ConsecutiveFailures);
    }

    [Fact]
    public async Task Recovery_OnlyQueriesAutomaticAudiobookNewznabDuringFallback()
    {
        var repository = new Mock<IIndexerRepository>();
        repository.Setup(r => r.GetEnabledAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync([
            new Indexer { Id = 1, Type = "Torrent", Implementation = "Torznab" },
            new Indexer { Id = 2, Type = "Usenet", Implementation = "Newznab", Categories = "3030" },
            new Indexer { Id = 3, Type = "Usenet", Implementation = "Newznab", Categories = "3000" },
            new Indexer { Id = 4, Type = "Usenet", Implementation = "Custom", Categories = "3030" }
        ]);
        var provider = new Mock<IIndexerSearchProvider>();
        provider.SetupGet(p => p.IndexerType).Returns("Torznab");
        provider.Setup(p => p.SearchAsync(It.IsAny<Indexer>(), It.IsAny<string>(), null, It.IsAny<SearchRequest?>()))
            .ReturnsAsync(new List<IndexerSearchResult>());
        var workflow = CreateWorkflow(repository.Object, [provider.Object]);
        var request = new SearchRequest { StallRecoveryToken = CancellationToken.None, StallUsenetOnly = true };
        var batch = await workflow.SearchIndexersWithDiagnosticsAsync("Book", isAutomaticSearch: true, request: request);
        Assert.Equal(2, Assert.Single(batch.IndexerOutcomes).IndexerId);
        repository.Verify(r => r.GetEnabledAsync(false, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Recovery_SkipsFailedFeedOnlyForRemainingVariantsAndReportsPartialCoverage()
    {
        var repository = new Mock<IIndexerRepository>();
        repository.Setup(r => r.GetEnabledAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Indexer { Id = 1, Type = "Torrent", Implementation = "Torznab" },
                new Indexer { Id = 2, Type = "Torrent", Implementation = "Torznab" }]);
        var provider = new Mock<IIndexerSearchProvider>();
        provider.SetupGet(p => p.IndexerType).Returns("Torznab");
        provider.Setup(p => p.SearchAsync(It.IsAny<Indexer>(), It.IsAny<string>(), null, It.IsAny<SearchRequest?>()))
            .Returns((Indexer feed, string query, string? _, SearchRequest? _) =>
                feed.Id == 1 && query == "first"
                    ? Task.FromException<List<IndexerSearchResult>>(new TimeoutException())
                    : Task.FromResult(new List<IndexerSearchResult> { new() { Title = "Available" } }));
        var workflow = CreateWorkflow(repository.Object, [provider.Object]);
        var summary = new Listenarr.Application.Downloads.Stalls.ReplacementSearchSummary();
        async Task<int> CountAsync(string query, SearchRequest request) =>
            (await workflow.SearchIndexersAsync(query, isAutomaticSearch: true, request: request)).Count;

        Assert.Equal(1, await CountAsync("first", summary.CreateRequest(CancellationToken.None)));
        Assert.Equal(1, await CountAsync("second", summary.CreateRequest(CancellationToken.None)));
        Assert.Contains("1 indexer unavailable", summary.Describe());
        Assert.Equal(2, await CountAsync("next", new SearchRequest { StallRecoveryToken = CancellationToken.None }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Timeout_CancelsSlowProviderAndKeepsSiblingResults(bool recovering)
    {
        var repository = new Mock<IIndexerRepository>();
        repository.Setup(r => r.GetEnabledAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Indexer { Id = 1, Type = "Torrent", Implementation = "Torznab" }, new Indexer { Id = 2, Type = "Torrent", Implementation = "Torznab" }]);
        var provider = new Mock<IIndexerSearchProvider>();
        provider.SetupGet(p => p.IndexerType).Returns("Torznab");
        provider.Setup(p => p.SearchAsync(It.IsAny<Indexer>(), It.IsAny<string>(), null, It.IsAny<SearchRequest?>()))
            .Returns(async (Indexer indexer, string _, string? _, SearchRequest? request) =>
            {
                if (indexer.Id == 1)
                {
                    await Task.Delay(Timeout.Infinite, request!.IndexerToken);
                }

                return new List<IndexerSearchResult> { new() { Title = "Available" } };
            });
        var workflow = CreateWorkflow(repository.Object, [provider.Object], timeoutMs: 100);
        var request = recovering ? new SearchRequest { StallRecoveryToken = CancellationToken.None } : null;
        var batch = await workflow.SearchIndexersWithDiagnosticsAsync("Book", isAutomaticSearch: true, request: request).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Available", Assert.Single(batch.Results).Title);
        Assert.Contains(batch.IndexerOutcomes, o => o.IndexerId == 1 && o.FailureReason == "IndexerTimeout");
    }

    private static IndexerSearchWorkflow CreateWorkflow(
        IIndexerRepository repository,
        IEnumerable<IIndexerSearchProvider> providers, IndexerSearchHealth? health = null, int timeoutMs = 55000) =>
        new(
            new HttpClient(),
            Mock.Of<IConfigurationService>(),
            repository,
            providers,
            new IndexerAdditionalSettingsParser(NullLogger<IndexerAdditionalSettingsParser>.Instance),
            NullLogger<IndexerSearchWorkflow>.Instance, health: health)
        { IndexerTimeout = TimeSpan.FromMilliseconds(timeoutMs) };
}
