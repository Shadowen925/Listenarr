using Listenarr.Tests.Common;
using Listenarr.Application.Downloads.Cleanup;
using Listenarr.Application.Downloads.Stalls;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Application.Downloads.Stalls
{
    [Trait("Name", nameof(StalledDownloadHandlingTests))]
    [Trait("Category", "Application")]
    public class StalledDownloadHandlingTests : BaseTests
    {
        private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        private static readonly StalledDownloadPolicy Policy = new() { AutoSearchAlternatives = true };

        private static DownloadClientConfiguration TorrentClient(string type = "deluge") =>
            new() { Id = "c1", Name = "Client", Type = type, IsEnabled = true };

        private static Download Active(DownloadStatus status = DownloadStatus.Downloading, long total = 100, long downloaded = 10) =>
            new()
            {
                Id = "d1",
                AudiobookId = 7,
                Title = "Book Old Release",
                DownloadClientId = "c1",
                Status = status,
                TotalSize = total,
                DownloadedSize = downloaded,
                Metadata = new() { ["ClientDownloadId"] = "hash-old" },
            };

        [Fact]
        public void Policy_ClientOverridesWinOverGlobal()
        {
            var settings = new ApplicationSettings { StalledTimeoutMinutes = 30, StalledMaxReplacementAttempts = 5 };
            var client = TorrentClient();
            client.Settings = new() { ["stalledTimeoutMinutes"] = "10", ["stalledCleanupBehavior"] = "none" };

            var policy = StalledDownloadPolicy.Resolve(settings, client);

            Assert.Equal(10, policy.StalledTimeoutMinutes);
            Assert.Equal(5, policy.MaxReplacementAttempts);
            Assert.Equal(StalledDownloadPolicy.CleanupNone, policy.CleanupBehavior);
        }

        [Fact]
        public void Policy_DefaultsAreSafe()
        {
            var policy = StalledDownloadPolicy.Resolve(null, null);
            Assert.True(policy.Enabled);
            Assert.Equal(60, policy.StalledTimeoutMinutes);
            Assert.Equal(15, policy.MetadataTimeoutMinutes);
            Assert.Equal(3, policy.MaxReplacementAttempts);
            Assert.Equal(StalledDownloadPolicy.CleanupNone, policy.CleanupBehavior);
            Assert.False(policy.AutoSearchAlternatives);
            Assert.True(policy.IgnoreManuallyPaused);
        }

        [Fact]
        public void ZeroSpeedAloneIsNotAStall_ButNoBytesForTimeoutIs()
        {
            var d = Active();
            var c = TorrentClient();
            Assert.Equal(StallVerdict.None, StallTracker.EvaluateObserved(d, c, Policy, T0));
            Assert.Equal(StallVerdict.None, StallTracker.EvaluateObserved(d, c, Policy, T0.AddMinutes(59)));
            Assert.Equal(StallVerdict.Stalled, StallTracker.EvaluateObserved(d, c, Policy, T0.AddMinutes(61)));
        }

        [Fact]
        public void NearCompletion_RespectsSmallAdvancesAndWaitsTwoStallWindows()
        {
            var download = Active(total: 1000, downloaded: 951);
            var policy = Policy with { MinimumProgressBytes = 100 };
            StallVerdict Poll(int minute) => StallTracker.EvaluateObserved(download, TorrentClient(), policy, T0.AddMinutes(minute));
            Assert.Equal(StallVerdict.None, Poll(0));
            Assert.Equal(StallVerdict.None, Poll(61));
            download.DownloadedSize++;
            Assert.Equal(StallVerdict.None, Poll(119));
            Assert.Equal(StallVerdict.None, Poll(121));
            Assert.Equal(StallVerdict.Stalled, Poll(240));
        }

        [Fact]
        public void ProgressResetsTheStallClock_AndClearsState()
        {
            var d = Active();
            var c = TorrentClient();
            StallTracker.EvaluateObserved(d, c, Policy, T0);
            Assert.Equal(StallVerdict.Stalled, StallTracker.EvaluateObserved(d, c, Policy, T0.AddMinutes(61)));

            d.DownloadedSize = 50;
            Assert.Equal(StallVerdict.None, StallTracker.EvaluateObserved(d, c, Policy, T0.AddMinutes(62)));
            Assert.Null(StallTracker.GetState(d));
            Assert.Equal(StallVerdict.None, StallTracker.EvaluateObserved(d, c, Policy, T0.AddMinutes(100)));
        }

        [Fact]
        public void MetadataPending_UsesShorterTimeoutAndIsLabelledSeparately()
        {
            var d = Active(total: 0, downloaded: 0);
            var c = TorrentClient();
            StallTracker.EvaluateObserved(d, c, Policy, T0);
            Assert.Equal(StallVerdict.MetadataPending, StallTracker.EvaluateObserved(d, c, Policy, T0.AddMinutes(5)));
            Assert.Equal("MetadataPending", StallTracker.GetState(d));
            Assert.Equal(StallVerdict.Stalled, StallTracker.EvaluateObserved(d, c, Policy, T0.AddMinutes(16)));
        }

        [Fact]
        public void ManuallyPausedDownloadsAreNotStalled()
        {
            var d = Active(DownloadStatus.Paused);
            var c = TorrentClient();
            StallTracker.EvaluateObserved(d, c, Policy, T0);
            Assert.Equal(StallVerdict.None, StallTracker.EvaluateObserved(d, c, Policy, T0.AddHours(5)));
        }

        [Theory]
        [InlineData("sabnzbd")]
        [InlineData("nzbget")]
        public void UsenetClientsNeverUseTorrentStallLogic(string type)
        {
            var d = Active();
            var c = TorrentClient(type);
            StallTracker.EvaluateObserved(d, c, Policy, T0);
            Assert.Equal(StallVerdict.None, StallTracker.EvaluateObserved(d, c, Policy, T0.AddHours(10)));
        }

        [Fact]
        public void TrackingSurvivesRestart_BecauseStateLivesInMetadata()
        {
            var d = Active();
            var c = TorrentClient();
            StallTracker.EvaluateObserved(d, c, Policy, T0);

            var reloaded = new Download
            {
                Id = d.Id,
                Status = d.Status,
                DownloadedSize = d.DownloadedSize,
                TotalSize = d.TotalSize,
                Metadata = new Dictionary<string, object>(d.Metadata),
            };
            Assert.Equal(StallVerdict.Stalled, StallTracker.EvaluateObserved(reloaded, c, Policy, T0.AddMinutes(90)));
        }

        [Fact]
        public void MissingFromClient_IsDiagnosticOnly_NeverStalled()
        {
            var d = Active();
            var c = TorrentClient();
            Assert.Equal(StallVerdict.None, StallTracker.EvaluateMissing(d, c, Policy, T0));
            Assert.Equal(StallVerdict.MissingFromClient, StallTracker.EvaluateMissing(d, c, Policy, T0.AddMinutes(20)));
            Assert.NotEqual("Stalled", StallTracker.GetState(d));
        }

        private sealed class Fixture
        {
            public Mock<IConfigurationService> Config = new();
            public Mock<IDownloadRepository> Repo = new();
            public Mock<IDownloadClientGateway> Gateway = new();
            public Mock<IRootFolderService> Roots = new();
            public DownloadQueueRemovalService Service;

            public Fixture(Download d, params string[] roots)
            {
                Config.Setup(c => c.GetDownloadClientConfigurationAsync("c1")).ReturnsAsync(TorrentClient());
                Repo.Setup(r => r.FindAsync(d.Id)).ReturnsAsync(d);
                Repo.Setup(r => r.GetAllAsync()).ReturnsAsync([d]);
                Gateway.Setup(g => g.RemoveAsync(It.IsAny<DownloadClientConfiguration>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
                Roots.Setup(r => r.GetAllAsync()).ReturnsAsync(roots.Select(p => new RootFolder { Path = p }).ToList());
                Service = new DownloadQueueRemovalService(Config.Object, Repo.Object, Gateway.Object, Roots.Object, new DownloadEventRecorder(Events, NullLogger<DownloadEventRecorder>.Instance), NullLogger<DownloadQueueRemovalService>.Instance);
            }

            public FakeEvents Events { get; } = new();

            public void GatewayThrows(string message) =>
                Gateway.Setup(g => g.RemoveAsync(It.IsAny<DownloadClientConfiguration>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException(message));

            public void VerifyGatewayCalls(Times times, bool? delete = null) =>
                Gateway.Verify(g => g.RemoveAsync(It.IsAny<DownloadClientConfiguration>(), It.IsAny<string>(), delete ?? It.IsAny<bool>(), It.IsAny<CancellationToken>()), times);
        }

        [Fact]
        public async Task Remove_ListenarrOnly_DoesNotContactClient()
        {
            var f = new Fixture(Active());
            var result = await f.Service.RemoveAsync("d1", null, DownloadRemovalMode.ListenarrOnly);
            Assert.True(result.Success);
            f.VerifyGatewayCalls(Times.Never());
            f.Repo.Verify(r => r.RemoveAsync("d1"), Times.Once);
        }

        [Theory]
        [InlineData(DownloadRemovalMode.ClientKeepFiles, false)]
        [InlineData(DownloadRemovalMode.ClientDeleteData, true)]
        public async Task Remove_ClientModes_PassCorrectDeleteFlagAndStoredHash(DownloadRemovalMode mode, bool delete)
        {
            var f = new Fixture(Active(), "/data");
            var result = await f.Service.RemoveAsync("d1", "c1", mode);
            Assert.True(result.Success);
            f.Gateway.Verify(g => g.RemoveAsync(It.IsAny<DownloadClientConfiguration>(), "hash-old", delete, It.IsAny<CancellationToken>()), Times.Once);
            f.Repo.Verify(r => r.RemoveAsync("d1"), Times.Once);
        }

        [Fact]
        public async Task Remove_ClientFailure_KeepsListenarrRecordAndReportsFailure()
        {
            var f = new Fixture(Active());
            f.GatewayThrows("boom");
            var result = await f.Service.RemoveAsync("d1", null, DownloadRemovalMode.ClientKeepFiles);
            Assert.False(result.Success);
            Assert.Equal(DownloadRemovalErrorCodes.ClientFailed, result.ErrorCode);
            f.Repo.Verify(r => r.RemoveAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task Remove_MissingRemote_ReportsSoUserCanChooseListenarrOnly()
        {
            var f = new Fixture(Active());
            f.GatewayThrows("Torrent not found");
            var result = await f.Service.RemoveAsync("d1", null, DownloadRemovalMode.ClientKeepFiles);
            Assert.False(result.Success);
            Assert.Equal(DownloadRemovalErrorCodes.MissingRemote, result.ErrorCode);
            f.Repo.Verify(r => r.RemoveAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task Remove_ClientIdMismatch_IsRejected()
        {
            var f = new Fixture(Active());
            var result = await f.Service.RemoveAsync("d1", "other", DownloadRemovalMode.ClientKeepFiles);
            Assert.Equal(DownloadRemovalErrorCodes.ClientMismatch, result.ErrorCode);
            f.VerifyGatewayCalls(Times.Never());
        }

        [Fact]
        public async Task Remove_DeleteData_RefusedWhenDownloadPathOverlapsLibraryRoot()
        {
            var d = Active();
            d.DownloadPath = "/data/Audiobooks/Some Book";
            var f = new Fixture(d, "/data");
            var result = await f.Service.RemoveAsync("d1", null, DownloadRemovalMode.ClientDeleteData);
            Assert.Equal(DownloadRemovalErrorCodes.UnsafeDelete, result.ErrorCode);
            f.VerifyGatewayCalls(Times.Never());
        }

        [Fact]
        public async Task Remove_DeleteData_RefusedForCompletedDownloads()
        {
            var f = new Fixture(Active(DownloadStatus.Completed));
            var result = await f.Service.RemoveAsync("d1", null, DownloadRemovalMode.ClientDeleteData);
            Assert.Equal(DownloadRemovalErrorCodes.UnsafeDelete, result.ErrorCode);
            f.VerifyGatewayCalls(Times.Never());
        }

        private sealed class FakeEvents : IDownloadEventRepository
        {
            public List<DownloadEvent> Items { get; } = [];
            public bool Throw { get; set; }

            public Task AddAsync(DownloadEvent downloadEvent, CancellationToken ct = default)
            {
                if (Throw) throw new InvalidOperationException("db down");
                Items.Add(downloadEvent);
                return Task.CompletedTask;
            }

            public Task<List<DownloadEvent>> GetRecentAsync(int limit, string? downloadId = null, CancellationToken ct = default)
                => Task.FromResult(Items.Take(limit).ToList());
        }

        private sealed class FakeRejections : IReleaseRejectionRepository
        {
            public List<ReleaseRejection> Items { get; } = [];

            public Task<bool> AddAsync(ReleaseRejection rejection, CancellationToken ct = default)
            {
                if (Items.Any(i => i.AudiobookId == rejection.AudiobookId && i.ReleaseKey == rejection.ReleaseKey))
                    return Task.FromResult(false);
                Items.Add(rejection);
                return Task.FromResult(true);
            }

            public Task<List<ReleaseRejection>> ListAsync(int? audiobookId, int limit = 500, CancellationToken ct = default)
                => Task.FromResult(Items.Where(i => audiobookId == null || i.AudiobookId == audiobookId).ToList());

            public Task<bool> RemoveAsync(int id, CancellationToken ct = default) => Task.FromResult(Items.RemoveAll(i => i.Id == id) > 0);

            public Task<int> ClearAsync(int audiobookId, CancellationToken ct = default) => Task.FromResult(Items.RemoveAll(i => i.AudiobookId == audiobookId));
        }

        private sealed class FixedTime(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private sealed class ReplacementFixture
        {
            public Download Old = Active();
            public Fixture Removal;
            public Mock<IAudiobookRepository> Audiobooks = new();
            public Mock<ISearchService> Search = new();
            public Mock<IQualityProfileService> Quality = new();
            public Mock<IDownloadSubmissionPreparer> Preparer = new();
            public Mock<IDownloadService> Downloads = new();
            public List<Download> History = [];
            public DownloadReplacementService Service;

            public ReplacementFixture()
            {
                Removal = new Fixture(Old);
                Removal.Repo.Setup(r => r.FindAsync("new-1")).ReturnsAsync(new Download
                {
                    Id = "new-1",
                    AudiobookId = 7,
                    DownloadClientId = "c1",
                    Metadata = new() { ["ClientDownloadId"] = new string('a', 40) }
                });
                Removal.Repo.Setup(r => r.GetByAudiobookIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(() => History);
                Removal.Repo.Setup(r => r.GetAllAsync()).ReturnsAsync(() => [Old]);
                Removal.Repo.Setup(r => r.GetActiveAsync()).ReturnsAsync(() => [Old]);
                Audiobooks.Setup(a => a.GetByIdAsync(7)).ReturnsAsync(new Audiobook { Id = 7, Title = "Book", QualityProfile = new QualityProfile() });
                Downloads.Setup(d => d.SendToDownloadClientAsync(It.IsAny<TrustedDownloadCandidate>(), It.IsAny<string?>(), It.IsAny<int?>())).ReturnsAsync("new-1");
                Removal.Gateway.Setup(g => g.FetchDownloadsAsync(It.IsAny<DownloadClientConfiguration>(), It.IsAny<List<Download>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((DownloadClientConfiguration _, List<Download> rows, CancellationToken _) =>
                    {
                        rows.Single().Metadata[StallMetadataKeys.Observed] = true;
                        return rows;
                    });
                Preparer.Setup(p => p.PrepareAsync(It.IsAny<TrustedDownloadCandidate>(), null, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new PreparedTorrentSubmission("Book", "A", "B", "idx", null, null, 1, "magnet", new string('a', 40), null, "magnet", null, []));
                Service = new DownloadReplacementService(
                    Removal.Repo.Object,
                    Audiobooks.Object,
                    Search.Object,
                    Quality.Object,
                    Downloads.Object,
                    Preparer.Object,
                    Removal.Gateway.Object,
                    Removal.Service,
                    Rejections,
                    new DownloadEventRecorder(Removal.Events, NullLogger<DownloadEventRecorder>.Instance),
                    new FixedTime(T0.AddHours(2)),
                    NullLogger<DownloadReplacementService>.Instance, Removal.Config.Object);
            }

            public FakeRejections Rejections { get; } = new();

            public void SetupResults(params SearchResult[] results)
            {
                Search.Setup(s => s.SearchIndexersAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<SearchSortBy>(), It.IsAny<SearchSortDirection>(), true, It.Is<SearchRequest?>(request => request != null && request.StallRecoveryToken.HasValue)))
                    .ReturnsAsync(results.Select(SearchResultConverters.ToIndexerSearchResult).ToList());
                Quality.Setup(q => q.ScoreSearchResults(It.IsAny<List<SearchResult>>(), It.IsAny<QualityProfile>()))
                    .ReturnsAsync((List<SearchResult> r, QualityProfile _) => r.Select(x => new QualityScore { SearchResult = x, TotalScore = x.Seeders ?? 0 }).ToList());
            }

            public void MarkStalled() => Old.Metadata[StallMetadataKeys.State] = "Stalled";

            public void VerifySubmissions(Times times) =>
                Downloads.Verify(d => d.SendToDownloadClientAsync(It.IsAny<TrustedDownloadCandidate>(), It.IsAny<string?>(), It.IsAny<int?>()), times);
        }

        private static SearchResult Release(string id, string title, int seeders) =>
            new()
            {
                Id = id,
                Title = title,
                Artist = "A",
                Album = "B",
                Source = "idx",
                MagnetLink = $"magnet:?xt=urn:btih:{id}",
                Seeders = seeders,
                Size = 1,
                DownloadType = "Torrent",
            };

        [Theory]
        [InlineData("success")]
        [InlineData("wrong-author")]
        [InlineData("wrong-narrator")]
        [InlineData("category")]
        [InlineData("no-link")]
        [InlineData("small")]
        [InlineData("unconfirmed")]
        [InlineData("failed")]
        [InlineData("disabled")]
        public async Task DelugeFallback_RequiresMatchingRecordingAndSabAcknowledgment(string scenario)
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            var sab = new DownloadClientConfiguration { Id = "sab", Type = "sabnzbd", IsEnabled = scenario != "disabled" };
            f.Removal.Config.Setup(c => c.GetDownloadClientConfigurationsAsync()).ReturnsAsync([sab]);
            f.Audiobooks.Setup(a => a.GetByIdAsync(7)).ReturnsAsync(new Audiobook
            {
                Id = 7,
                Title = "Royal Assassin",
                Authors = ["Robin Hobb"],
                Narrators = ["Paul Boehmer"],
                Runtime = 1200,
                QualityProfile = new QualityProfile()
            });
            var author = scenario == "wrong-author" ? "Adele Jordan" : "Robin Hobb";
            var item = new SearchResult
            {
                Id = "nz1",
                Artist = author,
                Title = author + " - Royal Assassin",
                Source = "nz",
                Category = scenario == "category" ? "7000" : "3030",
                DownloadType = "Usenet",
                NzbUrl = scenario == "no-link" ? "" : "https://example.org/book.nzb",
                Narrator = scenario == "wrong-narrator" ? "Other Reader" : "Paul Boehmer",
                Size = scenario == "small" ? 5000 : 800000000
            };
            f.SetupResults();
            f.Preparer.Setup(p => p.PrepareAsync(It.IsAny<TrustedDownloadCandidate>(), null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PreparedUsenetSubmission(item.Title, author, "", "nz", null, null, item.Size, item.NzbUrl, [1], "book.nzb"));
            f.Removal.Repo.Setup(r => r.FindAsync("new-1")).ReturnsAsync(new Download
            {
                Id = "new-1",
                AudiobookId = 7,
                DownloadClientId = "sab",
                Status = DownloadStatus.Queued,
                Metadata = new() { ["ClientDownloadId"] = scenario == "unconfirmed" ? "" : "SABnzbd_nzo_1" }
            });
            if (scenario == "failed")
                f.Downloads.Setup(d => d.SendToDownloadClientAsync(It.IsAny<TrustedDownloadCandidate>(), "sab", 7))
                    .ThrowsAsync(new InvalidOperationException());

            var calls = new List<bool>();
            using var pending = new StalledReleaseSearch("d1", (_, request) =>
            {
                calls.Add(request.StallUsenetOnly);
                return Task.FromResult(request.StallUsenetOnly
                    ? new List<IndexerSearchResult> { SearchResultConverters.ToIndexerSearchResult(item) } : []);
            }, TimeProvider.System);
            var outcome = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(),
                Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove }, pendingSearch: pending);
            if (scenario == "wrong-narrator") Assert.Contains("different narrator", outcome.Message);
            if (scenario == "wrong-author") Assert.Contains("verified author", outcome.Message);
            if (scenario == "category") Assert.Contains("outside the audiobook category", outcome.Message);
            if (scenario == "no-link") Assert.Contains("without a usable NZB link", outcome.Message);
            Assert.False(calls.First());
            Assert.Equal(scenario == "disabled" ? 0 : 1, calls.Count(x => x));
            if (scenario is "success" or "unconfirmed" or "failed")
                f.Downloads.Verify(d => d.SendToDownloadClientAsync(It.Is<TrustedDownloadCandidate>(
                    c => c.PreparedReplacement is PreparedUsenetSubmission), "sab", 7), Times.Once);
            else
                f.VerifySubmissions(Times.Never());
            if (scenario == "success")
            {
                Assert.True(outcome.Success);
                f.Removal.VerifyGatewayCalls(Times.Once(), false);
            }
            else
                f.Removal.VerifyGatewayCalls(Times.Never());
            if (scenario == "failed")
                Assert.Equal(DownloadStatus.Downloading, f.Old.Status);
        }

        private static TrustedDownloadCandidate Candidate() => TrustedDownloadCandidateFactory.Create(Release("9", "New Release", 1));

        [Fact]
        public async Task AutoReplace_PicksBestAlternativeExcludingCurrentAndFailedReleases()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.History.Add(new Download { Id = "old-failed", Status = DownloadStatus.Failed, Title = "Book Bad Release", AudiobookId = 7 });
            f.SetupResults(Release("1", "Book Old Release", 99), Release("2", "Book Bad Release", 50), Release("3", "Book Good Release", 5));

            var outcome = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy);

            Assert.True(outcome.Success);
            f.Downloads.Verify(d => d.SendToDownloadClientAsync(It.Is<TrustedDownloadCandidate>(c => c.Title == "Book Good Release"), "c1", 7), Times.Once);
            Assert.Equal(DownloadStatus.Failed, f.Old.Status);
            Assert.Equal(1, StallTracker.GetReplacementAttempts(f.Old));
            f.Removal.Gateway.Verify(g => g.RemoveAsync(It.IsAny<DownloadClientConfiguration>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task AutoReplace_NothingEligible_LeavesDownloadStalledAndDoesNotRemoveIt()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults(Release("1", "Book Old Release", 99));

            var outcome = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy);

            Assert.Equal(ReplacementOutcomeKind.NoEligibleRelease, outcome.Kind);
            Assert.Equal(DownloadStatus.Downloading, f.Old.Status);
            f.Removal.VerifyGatewayCalls(Times.Never());
            Assert.NotNull(f.Old.GetMetadataString(StallMetadataKeys.NextReplacementAt));
        }

        [Fact]
        public async Task AutoReplace_ShortQueryStillRequiresTheRightAuthor()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults();
            f.Audiobooks.Setup(a => a.GetByIdAsync(7)).ReturnsAsync(new Audiobook
            {
                Id = 7,
                Title = "Fools Quest",
                Authors = ["Robin Hobb"],
                QualityProfile = new QualityProfile()
            });
            var wrong = Release("2", "Fool's Quest - Other Writer", 50);
            wrong.Artist = "Other Writer";
            var correct = Release("3", "Robin Hobb - Fool's Quest", 4);
            correct.Artist = "Robin Hobb";
            var calls = new List<string>();
            using var pending = new StalledReleaseSearch("d1", (query, _) =>
            {
                calls.Add(query);
                return Task.FromResult<List<IndexerSearchResult>>(query == "Hobb Quest"
                    ? [SearchResultConverters.ToIndexerSearchResult(wrong), SearchResultConverters.ToIndexerSearchResult(correct)]
                    : []);
            }, TimeProvider.System);

            var result = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(),
                Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove }, pendingSearch: pending);

            Assert.Equal(["Fools Quest Robin Hobb", "Fools Quest", "Hobb Quest"], calls);
            Assert.True(result.Success, result.Message);
            var scored = Assert.IsType<List<SearchResult>>(Assert.Single(f.Quality.Invocations).Arguments[0]);
            Assert.Equal(correct.Title, Assert.Single(scored).Title);
        }

        [Fact]
        public async Task AutoReplace_FallsBackAfterExclusionsAndKeepsPartialFiles()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.Audiobooks.Setup(a => a.GetByIdAsync(7)).ReturnsAsync(new Audiobook { Id = 7, Title = "Book", Asin = "B123456789", QualityProfile = new QualityProfile() });
            f.SetupResults(Release("1", "Book Old Release", 9), Release("2", "Book Dead Release", 0));
            f.Search.Setup(s => s.SearchIndexersAsync("B123456789", It.IsAny<string?>(), It.IsAny<SearchSortBy>(), It.IsAny<SearchSortDirection>(), true, It.Is<SearchRequest?>(request => request != null && request.StallRecoveryToken.HasValue)))
                .ReturnsAsync(new List<IndexerSearchResult> { SearchResultConverters.ToIndexerSearchResult(Release("3", "Book Good Release", 4)) });

            var result = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove });

            Assert.True(result.Success);
            f.Removal.VerifyGatewayCalls(Times.Once(), false);
            f.VerifySubmissions(Times.Once());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AutoReplace_AbortsWhenProgressResumesOrTorrentDisappears(bool present)
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults(Release("2", "Book Good Release", 4));
            var live = Active();
            if (present)
            {
                live.Metadata[StallMetadataKeys.Observed] = true;
                live.DownloadedSize++;
            }

            f.Removal.Gateway.Setup(g => g.FetchDownloadsAsync(It.IsAny<DownloadClientConfiguration>(), It.IsAny<List<Download>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Download> { live });

            var result = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemoveAndDelete });

            Assert.Equal(ReplacementOutcomeKind.Skipped, result.Kind);
            Assert.Empty(f.Rejections.Items);
            f.Removal.VerifyGatewayCalls(Times.Never());
            f.VerifySubmissions(Times.Never());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AutoReplace_SlowSearchReturnsToPollAndRechecksTransfer(bool stillStalled)
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults();
            var calls = 0;
            var reply = new TaskCompletionSource<List<IndexerSearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var pending = new StalledReleaseSearch("d1", (_, _) =>
            {
                calls++;
                return reply.Task;
            }, TimeProvider.System);
            Task<ReplacementOutcome> Poll() => f.Service.TryAutoReplaceAsync("d1", TorrentClient(),
                Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove }, pendingSearch: pending);

            Assert.Equal(ReplacementOutcomeKind.Searching, (await Poll().WaitAsync(TimeSpan.FromSeconds(2))).Kind);
            Assert.Equal(ReplacementOutcomeKind.Searching, (await Poll()).Kind);
            Assert.Equal(0, StallTracker.GetReplacementAttempts(f.Old));
            Assert.Null(f.Old.GetMetadataString(StallMetadataKeys.NextReplacementAt));
            f.VerifySubmissions(Times.Never());

            reply.SetResult([SearchResultConverters.ToIndexerSearchResult(Release("2", "Book Good Release", 4))]);
            await pending.GetOrStart("Book", CancellationToken.None);
            if (!stillStalled)
            {
                f.Old.Status = DownloadStatus.Completed;
            }

            var result = await Poll();
            Assert.Equal(1, calls);
            Assert.Equal(stillStalled ? ReplacementOutcomeKind.Replaced : ReplacementOutcomeKind.Skipped, result.Kind);
            f.VerifySubmissions(stillStalled ? Times.Once() : Times.Never());
        }

        [Theory]
        [InlineData(true, "Book Healthy")]
        [InlineData(false, "Book Weak")]
        public async Task AutoReplace_ChecksOneMoreVariantBeforeTakingWeakRelease(bool hasBetter, string expected)
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults();
            f.Audiobooks.Setup(a => a.GetByIdAsync(7)).ReturnsAsync(new Audiobook
            {
                Id = 7,
                Title = "Book",
                Authors = ["A"],
                QualityProfile = new QualityProfile()
            });
            var calls = 0;
            var reply = new TaskCompletionSource<List<IndexerSearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var pending = new StalledReleaseSearch("d1", (_, _) =>
                ++calls == 1 ? Task.FromResult(new List<IndexerSearchResult>
                {
                    SearchResultConverters.ToIndexerSearchResult(Release("2", "Book Weak", 1))
                }) : reply.Task, TimeProvider.System);
            Task<ReplacementOutcome> Poll() => f.Service.TryAutoReplaceAsync("d1", TorrentClient(),
                Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove }, pendingSearch: pending);

            Assert.Equal(ReplacementOutcomeKind.Searching, (await Poll()).Kind);
            f.VerifySubmissions(Times.Never());
            reply.SetResult(hasBetter ? [SearchResultConverters.ToIndexerSearchResult(Release("3", "Book Healthy", 8))] : []);
            await pending.GetOrStart("Book", CancellationToken.None);

            Assert.True((await Poll()).Success);
            Assert.Equal(2, calls);
            f.Downloads.Verify(d => d.SendToDownloadClientAsync(
                It.Is<TrustedDownloadCandidate>(c => c.Title == expected && c.SelectionReason != null), "c1", 7), Times.Once);
        }

        [Fact]
        public async Task AutoReplace_FollowUpTimeoutLeavesOriginalTracked()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults();
            f.Audiobooks.Setup(a => a.GetByIdAsync(7)).ReturnsAsync(new Audiobook
            {
                Id = 7,
                Title = "Book",
                Authors = ["A"],
                QualityProfile = new QualityProfile()
            });
            using var pending = new StalledReleaseSearch("d1", (query, _) =>
                query == "Book" ? Task.FromException<List<IndexerSearchResult>>(new TimeoutException())
                : Task.FromResult(new List<IndexerSearchResult>
                {
                    SearchResultConverters.ToIndexerSearchResult(Release("2", "Book Weak", 1))
                }), TimeProvider.System);
            await f.Service.TryAutoReplaceAsync("d1", TorrentClient(),
                Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove }, pendingSearch: pending);

            Assert.Equal(DownloadStatus.Downloading, f.Old.Status);
            Assert.Contains("timed out", f.Old.GetMetadataString(StallMetadataKeys.Reason));
            f.VerifySubmissions(Times.Never());
            f.Removal.VerifyGatewayCalls(Times.Never(), false);
        }

        [Fact]
        public async Task AutoReplace_TitleFallbackSurvivesMultiplePollsWithoutRepeatingSearch()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults();
            f.Audiobooks.Setup(a => a.GetByIdAsync(7)).ReturnsAsync(new Audiobook
            {
                Id = 7,
                Title = "Book",
                Authors = ["A"],
                Asin = "B123456789",
                QualityProfile = new QualityProfile()
            });
            var calls = new List<string>();
            var reply = new TaskCompletionSource<List<IndexerSearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var pending = new StalledReleaseSearch("d1", (query, _) =>
            {
                calls.Add(query);
                return query == "Book" ? reply.Task : Task.FromResult(new List<IndexerSearchResult>());
            }, TimeProvider.System);
            Task<ReplacementOutcome> Poll() => f.Service.TryAutoReplaceAsync("d1", TorrentClient(),
                Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove }, pendingSearch: pending);

            Assert.Equal(ReplacementOutcomeKind.Searching, (await Poll()).Kind);
            Assert.Equal(ReplacementOutcomeKind.Searching, (await Poll()).Kind);
            reply.SetResult([SearchResultConverters.ToIndexerSearchResult(Release("2", "Book Good Release", 4))]);
            await pending.GetOrStart("Book", CancellationToken.None);
            Assert.True((await Poll()).Success);
            Assert.Equal(["Book A", "Book"], calls);
            f.VerifySubmissions(Times.Once());
        }

        [Fact]
        public async Task AutoReplace_DiscardingPendingLookupCancelsOnlyThatSearch()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            var reply = new TaskCompletionSource<List<IndexerSearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new StalledReleaseSearch("d1", (_, request) =>
            {
                var token = request.StallRecoveryToken!.Value;
                token.Register(() => reply.TrySetCanceled(token));
                return reply.Task;
            }, TimeProvider.System);
            var result = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy, pendingSearch: pending);
            Assert.Equal(ReplacementOutcomeKind.Searching, result.Kind);
            pending.Dispose();
            Assert.True(reply.Task.IsCanceled);
            f.VerifySubmissions(Times.Never());
        }

        [Fact]
        public async Task AutoReplace_ExplainsRejectedAlternativesAndChecksMetadataOnlyOnce()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.Audiobooks.Setup(a => a.GetByIdAsync(7)).ReturnsAsync(new Audiobook
            {
                Id = 7,
                Title = "Book",
                Asin = "B123456789",
                QualityProfile = new QualityProfile()
            });
            f.SetupResults(Release("2", "Book Dead", 0), Release("3", "Book Unavailable", 4), Release("4", "Wrong", 6));
            f.Preparer.Setup(p => p.PrepareAsync(It.IsAny<TrustedDownloadCandidate>(), null, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new DownloadClientSubmissionException("private feed URL"));

            var outcome = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy);

            Assert.Contains("1 without seeders", outcome.Message);
            Assert.Contains("1 with unavailable metadata", outcome.Message);
            Assert.Contains("1 book, author or edition mismatch", outcome.Message);
            Assert.DoesNotContain("private", outcome.Message);
            Assert.Single(f.Preparer.Invocations);
            Assert.Equal(0, StallTracker.GetReplacementAttempts(f.Old));
        }

        [Fact]
        public async Task AutoReplace_SearchTimeoutBacksOffWithoutSpendingAttempts()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.Search.Setup(s => s.SearchIndexersAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<SearchSortBy>(), It.IsAny<SearchSortDirection>(), true, It.Is<SearchRequest?>(request => request != null && request.StallRecoveryToken.HasValue)))
                .ThrowsAsync(new TaskCanceledException());

            await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy);
            var retry = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy);

            Assert.Equal(ReplacementOutcomeKind.Skipped, retry.Kind);
            Assert.Equal(0, StallTracker.GetReplacementAttempts(f.Old));
            Assert.Single(f.Search.Invocations);
            f.Removal.VerifyGatewayCalls(Times.Never());
            f.VerifySubmissions(Times.Never());
        }

        [Fact]
        public async Task AutoReplace_CleanupFailureKeepsAcceptedReplacementWithoutResubmitting()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults(Release("2", "Book Good Release", 4));
            f.Removal.GatewayThrows("torrent not found");
            var policy = Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove };

            var result = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), policy);
            var retry = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), policy);

            Assert.True(result.Success);
            Assert.False(result.RemovedOld);
            Assert.Equal("CleanupPending", f.Old.GetMetadataString(StallMetadataKeys.ReplacementState));
            Assert.Equal(ReplacementOutcomeKind.Skipped, retry.Kind);
            Assert.Null(f.Old.GetMetadataString(StallMetadataKeys.Blocklisted));
            Assert.Empty(f.Rejections.Items);
            f.Removal.VerifyGatewayCalls(Times.Once(), false);
            f.VerifySubmissions(Times.Once());
        }

        [Fact]
        public async Task AutoReplace_DelugeRejectsSubmission_KeepsOriginalTrackedAndBacksOff()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults(Release("2", "Book Good Release", 4));
            f.Downloads.Setup(d => d.SendToDownloadClientAsync(It.IsAny<TrustedDownloadCandidate>(), "c1", 7))
                .ThrowsAsync(new DownloadClientSubmissionException("client unavailable"));
            var policy = Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove };
            var result = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), policy);
            var retry = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), policy);

            Assert.Equal(ReplacementOutcomeKind.SubmissionFailed, result.Kind);
            Assert.False(result.RemovedOld);
            Assert.Equal(DownloadStatus.Downloading, f.Old.Status);
            Assert.Equal(ReplacementOutcomeKind.Skipped, retry.Kind);
            Assert.Empty(f.Rejections.Items);
            f.Removal.VerifyGatewayCalls(Times.Never());
            f.VerifySubmissions(Times.Once());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Recovery_InterruptedDelugeSubmissionNeverRemovesOrDuplicates(bool active)
        {
            var f = new ReplacementFixture();
            f.Old.Status = DownloadStatus.Failed;
            f.Old.Metadata["Replacement.PreviousStatus"] = "Downloading";
            f.Old.Metadata[StallMetadataKeys.ReplacementState] = "Submitting";
            if (active)
            {
                f.History.Add(new Download { Id = "new-1", Status = DownloadStatus.Queued, AudiobookId = 7 });
            }

            Assert.Equal(1, await f.Service.RecoverInterruptedAsync());
            Assert.Equal(active ? DownloadStatus.Failed : DownloadStatus.Downloading, f.Old.Status);
            Assert.Equal(0, await f.Service.RecoverInterruptedAsync());
            f.Removal.VerifyGatewayCalls(Times.Never());
            f.VerifySubmissions(Times.Never());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AutoReplace_UnavailableMetadataOrSameResolvedHashLeavesTransferAlone(bool unavailable)
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults(Release("2", "Book Alternative", 5));
            if (unavailable)
            {
                f.Preparer.Setup(p => p.PrepareAsync(It.IsAny<TrustedDownloadCandidate>(), null, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new DownloadClientSubmissionException("HTTP 404"));
            }
            else
            {
                f.Old.Metadata["TorrentHash"] = new string('a', 40);
            }

            var outcome = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove });

            Assert.Equal(ReplacementOutcomeKind.NoEligibleRelease, outcome.Kind);
            Assert.Equal(0, StallTracker.GetReplacementAttempts(f.Old));
            Assert.Equal(DownloadStatus.Downloading, f.Old.Status);
            f.Removal.VerifyGatewayCalls(Times.Never());
            f.VerifySubmissions(Times.Never());
        }

        [Fact]
        public async Task AutoReplace_AnotherBookAlreadyOwnsResolvedHash_SkipsPack()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults(Release("2", "Book Alternative", 5));
            var other = Active();
            other.Id = "other";
            other.AudiobookId = 8;
            other.Metadata["ClientDownloadId"] = new string('A', 40);
            f.Removal.Repo.Setup(r => r.GetActiveAsync()).ReturnsAsync(new List<Download> { f.Old, other });

            var result = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove });

            Assert.Equal(ReplacementOutcomeKind.NoEligibleRelease, result.Kind);
            Assert.Equal(0, StallTracker.GetReplacementAttempts(f.Old));
            f.VerifySubmissions(Times.Never());
            f.Removal.VerifyGatewayCalls(Times.Never());
        }

        [Fact]
        public async Task AutoReplace_BrokenTopResultUsesNextPreparedReleaseBeforeCleanup()
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.SetupResults(Release("2", "Book Broken", 9), Release("3", "Book Available", 5));
            f.Preparer.Setup(p => p.PrepareAsync(It.Is<TrustedDownloadCandidate>(c => c.Id == "2"), null, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new DownloadClientSubmissionException("HTTP 404"));
            var removedAtSubmission = true;
            f.Downloads.Setup(d => d.SendToDownloadClientAsync(It.Is<TrustedDownloadCandidate>(c => c.Id == "3"), "c1", 7))
                .Callback(() => removedAtSubmission = f.Removal.Gateway.Invocations.Any(call => call.Method.Name == nameof(IDownloadClientGateway.RemoveAsync)))
                .ReturnsAsync("new-1");

            var result = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy with { CleanupBehavior = StalledDownloadPolicy.CleanupRemove });

            Assert.True(result.Success);
            Assert.True(result.RemovedOld);
            Assert.False(removedAtSubmission);
            f.VerifySubmissions(Times.Once());
            f.Removal.VerifyGatewayCalls(Times.Once(), false);
        }

        [Theory]
        [InlineData(2, true)]
        [InlineData(3, false)]
        [InlineData(4, false)]
        public async Task AutoReplace_EnforcesLimitBeforeSearchingOrTouchingClient(int attempts, bool allowed)
        {
            var f = new ReplacementFixture();
            f.MarkStalled();
            f.Old.Metadata[StallMetadataKeys.ReplacementAttempts] = attempts.ToString();
            var release = Release("3", "Book Good Release", 5);
            f.SetupResults(release);
            var calls = 0;
            using var pending = new StalledReleaseSearch("d1", (_, _) =>
            {
                calls++;
                return Task.FromResult(new List<IndexerSearchResult> { SearchResultConverters.ToIndexerSearchResult(release) });
            }, TimeProvider.System);

            var outcome = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(),
                Policy with { MaxReplacementAttempts = 3 }, pendingSearch: pending);

            Assert.Equal(allowed ? ReplacementOutcomeKind.Replaced : ReplacementOutcomeKind.NotAllowed, outcome.Kind);
            Assert.Equal(allowed ? 1 : 0, calls);
            Assert.Equal(allowed ? 3 : attempts, StallTracker.GetReplacementAttempts(f.Old));
            f.Removal.Repo.Verify(repo => repo.UpdateMetadataAsync("new-1", StallMetadataKeys.ReplacementAttempts, "3"),
                allowed ? Times.Once() : Times.Never());
            f.VerifySubmissions(allowed ? Times.Once() : Times.Never());
            if (!allowed)
            {
                f.Removal.VerifyGatewayCalls(Times.Never());
            }
        }

        [Fact]
        public async Task AutoReplace_DoesNothingWhenNotStalledOrDisabled()
        {
            var f = new ReplacementFixture();
            f.SetupResults(Release("3", "Book Good Release", 5));
            Assert.Equal(ReplacementOutcomeKind.Skipped, (await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy)).Kind);

            f.MarkStalled();
            var off = Policy with { AutoSearchAlternatives = false };
            Assert.Equal(ReplacementOutcomeKind.NotAllowed, (await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), off)).Kind);
            f.VerifySubmissions(Times.Never());
        }

        [Fact]
        public async Task ManualReplace_SubmissionFailure_ReportsPartialOutcome_AndRetrySkipsRemoval()
        {
            var f = new ReplacementFixture();
            f.Downloads.SetupSequence(d => d.SendToDownloadClientAsync(It.IsAny<TrustedDownloadCandidate>(), It.IsAny<string?>(), It.IsAny<int?>()))
                .ThrowsAsync(new DownloadClientSubmissionException("client down"))
                .ReturnsAsync("new-2");

            var first = await f.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles);
            Assert.Equal(ReplacementOutcomeKind.SubmissionFailed, first.Kind);
            Assert.True(first.RemovedOld);
            Assert.Equal("SubmitFailed", f.Old.GetMetadataString(StallMetadataKeys.ReplacementState));

            var retry = await f.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles);
            Assert.True(retry.Success);
            f.Removal.VerifyGatewayCalls(Times.Once());
        }

        [Fact]
        public async Task ManualReplace_RemovalFailure_StopsBeforeSubmitting()
        {
            var f = new ReplacementFixture();
            f.Removal.GatewayThrows("denied");

            var outcome = await f.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles);

            Assert.Equal(ReplacementOutcomeKind.RemovalFailed, outcome.Kind);
            Assert.Equal(DownloadStatus.Downloading, f.Old.Status);
            f.VerifySubmissions(Times.Never());
        }

        [Fact]
        public async Task ManualReplace_MissingRemote_StillReplaces()
        {
            var f = new ReplacementFixture();
            f.Removal.GatewayThrows("Torrent not found");

            var outcome = await f.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles);

            Assert.True(outcome.Success);
        }

        [Fact]
        public async Task ManualReplace_ClientIdentityMismatch_IsRejectedWithoutSideEffects()
        {
            var f = new ReplacementFixture();

            var outcome = await f.Service.ReplaceAsync("d1", "other-client", Candidate(), DownloadRemovalMode.ClientKeepFiles);

            Assert.Equal(DownloadRemovalErrorCodes.ClientMismatch, outcome.ErrorCode);
            Assert.Equal(DownloadStatus.Downloading, f.Old.Status);
            f.VerifySubmissions(Times.Never());
        }

        [Fact]
        public async Task ManualReplace_ConcurrentRequests_SubmitOnlyOnce()
        {
            var f = new ReplacementFixture();
            var gate = new TaskCompletionSource<bool>();
            f.Downloads.Setup(d => d.SendToDownloadClientAsync(It.IsAny<TrustedDownloadCandidate>(), It.IsAny<string?>(), It.IsAny<int?>()))
                .Returns(async () =>
                {
                    await gate.Task;
                    return "new-1";
                });

            var first = f.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles);
            await Task.Delay(200);
            var second = await f.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles);
            gate.SetResult(true);
            var firstResult = await first;

            Assert.Equal(ReplacementOutcomeKind.AlreadyInProgress, second.Kind);
            Assert.True(firstResult.Success);
            f.VerifySubmissions(Times.Once());
        }

        [Fact]
        public async Task ManualReplace_PersistsRejection_AndItSurvivesHistoryCleanup()
        {
            var f = new ReplacementFixture();
            f.SetupResults(Release("1", "Book Old Release", 99), Release("3", "Book Good Release", 5));

            var replacement = await f.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles);
            Assert.True(replacement.Success, replacement.Message);
            Assert.Contains(f.Rejections.Items, r => r.AudiobookId == 7 && r.ReleaseKey == ReleaseRejection.HashKey("HASH-OLD"));

            // Failed history is wiped; the durable rejection must still exclude the old release.
            f.History.Clear();
            f.Old.Status = DownloadStatus.Downloading;
            f.MarkStalled();
            f.Old.Metadata.Remove(StallMetadataKeys.ReplacementState);
            var outcome = await f.Service.TryAutoReplaceAsync("d1", TorrentClient(), Policy);

            Assert.True(outcome.Success);
            f.Downloads.Verify(d => d.SendToDownloadClientAsync(It.Is<TrustedDownloadCandidate>(c => c.Title == "Book Good Release"), "c1", 7), Times.AtLeastOnce);
            f.Downloads.Verify(d => d.SendToDownloadClientAsync(It.Is<TrustedDownloadCandidate>(c => c.Title == "Book Old Release"), It.IsAny<string?>(), It.IsAny<int?>()), Times.Never);
        }

        [Fact]
        public async Task ManualReplace_RemovalFailure_DoesNotBlocklist()
        {
            var f = new ReplacementFixture();
            f.Removal.GatewayThrows("client outage");

            await f.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles);

            Assert.Empty(f.Rejections.Items);
        }

        [Fact]
        public async Task Replacement_RecordsEvents_AndRecorderFailureNeverBreaksIt()
        {
            var f = new ReplacementFixture();
            Assert.True((await f.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles)).Success);
            Assert.Contains(f.Removal.Events.Items, e => e.EventType == DownloadEventTypes.ReplacementSelected);
            Assert.Contains(f.Removal.Events.Items, e => e.EventType == DownloadEventTypes.PreviousRemoved);
            Assert.Contains(f.Removal.Events.Items, e => e.EventType == DownloadEventTypes.ReplacementSubmitted);

            var g = new ReplacementFixture();
            g.Removal.Events.Throw = true;
            Assert.True((await g.Service.ReplaceAsync("d1", "c1", Candidate(), DownloadRemovalMode.ClientKeepFiles)).Success);
        }

        [Fact]
        public async Task Recovery_RemovingState_IsClearedWithoutTouchingClient()
        {
            var f = new ReplacementFixture();
            f.Old.Metadata[StallMetadataKeys.ReplacementState] = "Removing";

            var count = await f.Service.RecoverInterruptedAsync(CancellationToken.None);

            Assert.Equal(1, count);
            Assert.Equal("RemovalUncertain", f.Old.GetMetadataString(StallMetadataKeys.ReplacementState));
            f.Removal.VerifyGatewayCalls(Times.Never());
            f.VerifySubmissions(Times.Never());
        }

        [Fact]
        public async Task Recovery_RemovedState_BecomesRetryableSubmitFailed()
        {
            var f = new ReplacementFixture();
            f.Old.Status = DownloadStatus.Failed;
            f.Old.Metadata[StallMetadataKeys.ReplacementState] = "Removed";

            await f.Service.RecoverInterruptedAsync(CancellationToken.None);

            Assert.Equal("SubmitFailed", f.Old.GetMetadataString(StallMetadataKeys.ReplacementState));
            f.VerifySubmissions(Times.Never());
        }

        [Fact]
        public void EventRecorder_Sanitize_RemovesUrlsAndTruncates()
        {
            var s = DownloadEventRecorder.Sanitize("failed http://user:pw@host/x?apikey=SECRET and magnet:?xt=urn:btih:abc");
            Assert.DoesNotContain("SECRET", s);
            Assert.DoesNotContain("magnet", s);
            Assert.Contains("[url]", s);
            Assert.Equal(500, DownloadEventRecorder.Sanitize(new string('x', 900))!.Length);
            Assert.Null(DownloadEventRecorder.Sanitize("  "));
        }

        [Fact]
        public void ReleaseRejection_KeysAreNormalized()
        {
            Assert.Equal("hash:abcdef", ReleaseRejection.HashKey("  ABCDEF "));
            Assert.Equal(string.Empty, ReleaseRejection.HashKey(null));
            Assert.Equal(ReleaseRejection.MaxKeyLength, ReleaseRejection.TitleKey(new string('A', 500)).Length);
        }

        [Theory]
        [InlineData(4, "stalledTimeoutMinutes")]
        [InlineData(10081, "stalledTimeoutMinutes")]
        [InlineData(0, "stalledMetadataTimeoutMinutes")]
        [InlineData(11, "stalledMaxReplacementAttempts")]
        [InlineData(1441, "stalledRetryDelayMinutes")]
        [InlineData(0, "stalledMinimumProgressBytes")]
        public void SettingsValidator_RejectsOutOfRangeValues(int value, string field)
        {
            var s = new ApplicationSettings();
            switch (field)
            {
                case "stalledTimeoutMinutes": s.StalledTimeoutMinutes = value; break;
                case "stalledMetadataTimeoutMinutes": s.StalledMetadataTimeoutMinutes = value; break;
                case "stalledMaxReplacementAttempts": s.StalledMaxReplacementAttempts = value; break;
                case "stalledRetryDelayMinutes": s.StalledRetryDelayMinutes = value; break;
                default: s.StalledMinimumProgressBytes = value; break;
            }
            Assert.Throws<ArgumentException>(() => StalledSettingsValidator.Validate(s));
        }

        [Fact]
        public void SettingsValidator_AcceptsDefaultsAndRejectsBadCleanup()
        {
            StalledSettingsValidator.Validate(new ApplicationSettings());
            StalledSettingsValidator.Validate(new ApplicationSettings { StalledTimeoutMinutes = 5, StalledCleanupBehavior = "remove_and_delete" });
            Assert.Throws<ArgumentException>(() => StalledSettingsValidator.Validate(new ApplicationSettings { StalledCleanupBehavior = "rm -rf" }));
        }
    }
}
