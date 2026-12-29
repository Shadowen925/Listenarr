using Listenarr.Application.Audiobookshelf.Models;

namespace Listenarr.Application.Audiobookshelf.Contracts;

public interface IAudiobookshelfIntegrationService
{
    Task<AudiobookshelfImportConnectionSettings> GetConnectionSettingsAsync();

    Task<AudiobookshelfImportConnectionSettings> SaveConnectionSettingsAsync(
        AudiobookshelfImportConnectionSettings settings);

    Task<IReadOnlyList<ListeningMatch>> GetListeningMatchesAsync(CancellationToken cancellationToken);

    Task TestConnectionAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AudiobookshelfLibrary>> GetLibrariesAsync(
        CancellationToken cancellationToken = default);

    Task<AudiobookshelfImportPreview> PreviewImportAsync(
        string libraryId,
        CancellationToken cancellationToken = default);

    Task<AudiobookshelfImportResult> ImportAsync(
        AudiobookshelfImportRequest request,
        CancellationToken cancellationToken = default);

    Task<AudiobookshelfSeriesSyncPreview> PreviewSeriesSyncAsync(
        string libraryId,
        CancellationToken cancellationToken = default);

    Task<AudiobookshelfSeriesSyncResult> SynchronizeSeriesAsync(
        AudiobookshelfSeriesSyncRequest request,
        CancellationToken cancellationToken = default);

    Task<bool> TriggerLibraryScanAsync(
        string libraryId,
        CancellationToken cancellationToken = default);

    Task<bool> TriggerScanForAudiobookAsync(
        int audiobookId,
        CancellationToken cancellationToken = default);

    Task<AudiobookshelfImage> GetItemCoverAsync(
        string itemId,
        CancellationToken cancellationToken = default);
}
