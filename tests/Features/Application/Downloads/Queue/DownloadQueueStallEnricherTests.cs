using Listenarr.Application.Downloads.Stalls;
using Listenarr.Tests.Common;

namespace Listenarr.Tests.Features.Application.Downloads.Queue
{
    [Trait("Name", "DownloadQueueStallEnricherTests")]
    [Trait("Category", "DownloadQueueStallEnricher")]
    public sealed class DownloadQueueStallEnricherTests : BaseTests
    {
        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 3)]
        public void Apply_UsesClientOverrideToShowRetrySchedule(bool enabled, int limit)
        {
            var client = CreateClient("client-a");
            client.Settings = new() { ["stalledAutoSearchAlternatives"] = enabled, ["stalledMaxReplacementAttempts"] = 3 };
            var download = CreateStalledDownload("d", client.Id);
            download.Metadata["SelectionReason"] = "12 reported seeders.";
            download.Metadata[StallMetadataKeys.NextReplacementAt] = "2026-12-24T15:00:00Z";
            var item = new QueueItem { Id = download.Id, DownloadClientId = client.Id };

            DownloadQueueStallEnricher.Apply([item], [download], [client], new HashSet<string> { client.Id },
                new ApplicationSettings { StalledAutoSearchAlternatives = !enabled });

            Assert.Equal("12 reported seeders.", item.SelectionReason);
            Assert.Equal(limit, item.AutomaticReplacementLimit);
            Assert.Equal(enabled, item.NextReplacementAt.HasValue);
        }

        [Fact]
        public void Apply_SharedDelugeHash_ShowsBothOwnersWithoutLiveProgress()
        {
            var client = CreateClient("deluge");
            client.Type = "deluge";
            var first = CreateStalledDownload("first", client.Id);
            first.AudiobookId = 1;
            first.Metadata["ClientDownloadId"] = new string('a', 40);
            var second = CreateStalledDownload("second", client.Id);
            second.AudiobookId = 2;
            second.Metadata["ClientDownloadId"] = new string('A', 40);
            var items = new List<QueueItem>();

            DownloadQueueStallEnricher.Apply(items, [first, second], [client], new HashSet<string> { client.Id });

            Assert.Equal(2, items.Count);
            Assert.All(items, item =>
            {
                Assert.Equal("NeedsAttention", item.RecoveryState);
                Assert.False(item.MissingFromClient);
                Assert.False(item.CanRemove);
                Assert.Null(item.StallState);
            });

            second.DownloadClientId = "another";
            Assert.Empty(DelugeOwnership.ConflictingIds(client, [first, second]));
            second.DownloadClientId = client.Id;
            second.Status = DownloadStatus.Failed;
            Assert.Empty(DelugeOwnership.ConflictingIds(client, [first, second]));
        }

        [Fact]
        [Trait("Method", "Apply")]
        public void Apply_DuplicateQueueEntries_EnrichesEveryMatchingEntry()
        {
            var client = CreateClient("client-a");
            var download = CreateStalledDownload("shared-id", client.Id);
            var items = new List<QueueItem>
            {
                new() { Id = download.Id, DownloadClientId = client.Id },
                new() { Id = download.Id, DownloadClientId = client.Id }
            };

            DownloadQueueStallEnricher.Apply(items, [download], [client], new HashSet<string> { client.Id });

            Assert.Equal(2, items.Count);
            Assert.All(items, item => Assert.Equal(nameof(StallVerdict.Stalled), item.StallState));
        }

        [Fact]
        [Trait("Method", "Apply")]
        public void Apply_CollidingIdsAcrossClients_KeepsClientOwnershipAndAddsSyntheticOnce()
        {
            var clientA = CreateClient("client-a");
            var clientB = CreateClient("client-b");
            var downloadA = CreateStalledDownload("shared-external-id", clientA.Id);
            var downloadB = new Download
            {
                Id = "tracked-download-b",
                DownloadClientId = clientB.Id,
                Status = DownloadStatus.ImportPending,
                Metadata = new Dictionary<string, object>
                {
                    ["Recovery.State"] = "NeedsAttention"
                }
            };
            var items = new List<QueueItem>
            {
                new() { Id = "shared-external-id", DownloadClientId = clientA.Id },
                new() { Id = "shared-external-id", DownloadClientId = clientB.Id }
            };

            DownloadQueueStallEnricher.Apply(
                items,
                [downloadA, downloadB, downloadB],
                [clientA, clientB],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { clientA.Id, clientB.Id });

            Assert.Equal(nameof(StallVerdict.Stalled), items.Single(item => item.DownloadClientId == clientA.Id).StallState);
            Assert.Null(items.Single(item => item.DownloadClientId == clientB.Id && item.Id == "shared-external-id").StallState);

            var syntheticItems = items.Where(item => item.Id == downloadB.Id).ToList();
            var synthetic = Assert.Single(syntheticItems);
            Assert.Equal(clientB.Id, synthetic.DownloadClientId);
            Assert.True(synthetic.MissingFromClient);
        }

        private static DownloadClientConfiguration CreateClient(string id) =>
            new()
            {
                Id = id,
                Name = id,
                Type = "qbittorrent",
                IsEnabled = true
            };

        private static Download CreateStalledDownload(string id, string clientId) =>
            new()
            {
                Id = id,
                DownloadClientId = clientId,
                Status = DownloadStatus.Downloading,
                Metadata = new Dictionary<string, object>
                {
                    [StallMetadataKeys.State] = nameof(StallVerdict.Stalled)
                }
            };
    }
}
