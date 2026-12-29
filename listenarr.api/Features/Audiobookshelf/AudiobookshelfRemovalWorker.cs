using System.Text.Json;
using Listenarr.Application.Audiobookshelf;
using Listenarr.Application.Audiobookshelf.Contracts;
using Listenarr.Application.Audiobookshelf.Models;
using Microsoft.AspNetCore.Mvc;

namespace Listenarr.Api.Features.Audiobookshelf;

// Opt in by putting the mapped library ID in config/audiobookshelf-removals.txt.
// A missing playable link is never evidence of deletion. Compare full inventories instead.
internal sealed class AudiobookshelfRemovalWorker(
    IServiceScopeFactory scopes,
    ILogger<AudiobookshelfRemovalWorker> logger) : BackgroundService
{
    internal sealed record Link(int BookId, Guid ItemId, string Path, string? Asin, string Files);
    private sealed record Baseline(string Mapping, Link[] Links);
    private Link? _pending;
    private int _misses;
    private bool _reported;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await CheckAsync(scope.ServiceProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Reset();
                logger.LogWarning("Audiobookshelf removal check skipped ({Reason})", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void Reset()
    {
        _pending = null;
        _misses = 0;
    }

    private static string FileIds(Audiobook book) =>
        string.Join(",", (book.Files ?? []).Select(f => f.Id).Order());

    internal static bool SameBook(Link link, Audiobook book) =>
        link.BookId == book.Id && book.Asin == link.Asin && book.BasePath != null &&
        Path.TrimEndingDirectorySeparator(book.BasePath) == link.Path &&
        link.Files.Length > 0 && FileIds(book) == link.Files;

    internal static (Link[] Current, Link[] Absent) Compare(
        IReadOnlyList<AudioListing> items, AudiobookshelfLibrary library, string root,
        IReadOnlyList<Audiobook> books, Link[] previous)
    {
        var paths = items.ToLookup(i =>
        {
            if (!AudiobookshelfPathMapper.TryMapPath(i.Path, library.FolderPaths, root, out var mapped))
                throw new InvalidDataException("Unmapped inventory path.");
            return Path.TrimEndingDirectorySeparator(mapped);
        }, StringComparer.Ordinal);
        var ids = items.Select(i => i.ItemId).ToHashSet();
        var asins = items.Where(i => !string.IsNullOrWhiteSpace(i.Asin))
            .Select(i => i.Asin).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var current = new List<Link>();
        var absent = new List<Link>();
        var known = previous.ToDictionary(l => l.BookId);
        foreach (var group in books.Where(b => !string.IsNullOrWhiteSpace(b.BasePath))
                     .GroupBy(b => Path.TrimEndingDirectorySeparator(b.BasePath!), StringComparer.Ordinal))
        {
            if (group.Count() != 1) continue;
            var book = group.Single();
            var candidates = paths[group.Key].ToArray();
            if (candidates.Length == 0 && known.TryGetValue(book.Id, out var old) &&
                SameBook(old, book) && !ids.Contains(old.ItemId) &&
                (string.IsNullOrWhiteSpace(old.Asin) || !asins.Contains(old.Asin)))
                absent.Add(old);
            if (candidates.Length != 1 || book.Files is not { Count: > 0 }) continue;
            var item = candidates[0];
            if (item.Tracks != book.Files.Count ||
                (!string.IsNullOrWhiteSpace(item.Asin) && !string.IsNullOrWhiteSpace(book.Asin) &&
                 !string.Equals(item.Asin, book.Asin, StringComparison.OrdinalIgnoreCase))) continue;
            current.Add(new Link(book.Id, item.ItemId, group.Key, book.Asin, FileIds(book)));
        }
        return (current.OrderBy(x => x.BookId).ToArray(), absent.ToArray());
    }

    internal bool Confirm(Link[] absent)
    {
        if (absent.Length != 1)
        {
            Reset();
            return false;
        }
        if (_pending != absent[0]) Reset();
        _pending = absent[0];
        return ++_misses >= 3;
    }

    private async Task CheckAsync(IServiceProvider services, CancellationToken token)
    {
        var config = services.GetRequiredService<IApplicationPathService>().ConfigRootPath;
        var enable = Path.Combine(config, "audiobookshelf-removals.txt");
        var state = Path.Combine(config, "audiobookshelf-removals.json");
        if (!File.Exists(enable))
        {
            Reset();
            return;
        }
        var libraryId = (await File.ReadAllTextAsync(enable, token)).Trim();
        if (!Guid.TryParse(libraryId, out _)) throw new InvalidDataException();
        var connection = await services.GetRequiredService<IConfigurationService>()
            .GetAudiobookshelfImportSettingsAsync(true);
        if (string.IsNullOrWhiteSpace(connection.ApiKey)) throw new InvalidOperationException();
        var client = services.GetRequiredService<IAudiobookshelfClient>();
        var library = (await client.GetLibrariesAsync(connection.Url, connection.ApiKey, token))
            .Single(l => l.Id == libraryId && l.MediaType == "book");
        var root = (await services.GetRequiredService<IRootFolderRepository>().GetAllAsync())
            .Single(r => r.AudiobookshelfLibraryId == libraryId);
        var mapping = JsonSerializer.Serialize(new
        {
            Origin = new Uri(connection.Url).GetLeftPart(UriPartial.Path),
            library.Id,
            library.FolderPaths,
            RootId = root.Id,
            root.Path
        });
        var baseline = File.Exists(state)
            ? JsonSerializer.Deserialize<Baseline>(await File.ReadAllTextAsync(state, token)) : null;
        var previous = baseline?.Mapping == mapping ? baseline.Links : [];
        var items = await client.GetRemovalInventoryAsync(connection.Url, connection.ApiKey, libraryId, token);
        var books = await services.GetRequiredService<IAudiobookRepository>().GetLibraryAsync();
        var (current, absent) = Compare(items, library, root.Path, books, previous);
        if (current.Length == 0 || current.Length < previous.Length - 1 || absent.Length > 1)
        {
            Reset();
            logger.LogWarning("Holding Audiobookshelf removals for review after multiple or incomplete changes");
            return;
        }
        var confirmed = Confirm(absent);
        if (absent.Length == 1)
        {
            if (!confirmed) return;
            var link = absent[0];
            if (!await client.IsItemRemovedAsync(connection.Url, connection.ApiKey, link.ItemId, token))
            {
                Reset();
                return;
            }

            var downloads = services.GetRequiredService<IDownloadRepository>();
            var result = await services.GetRequiredService<LibraryDeleteWorkflow>()
                .RemoveFromShelfAsync(link.BookId, async b =>
                {
                    if (!SameBook(link, b) || (await File.ReadAllTextAsync(enable, token)).Trim() != libraryId)
                        return false;
                    var active = await downloads.GetActiveAudiobookIdsAsync(
                    [
                        DownloadStatus.Queued, DownloadStatus.Downloading, DownloadStatus.Paused,
                        DownloadStatus.Ready, DownloadStatus.Processing, DownloadStatus.Completed,
                        DownloadStatus.ImportPending, DownloadStatus.ImportBlocked
                    ]);
                    return !active.Contains(link.BookId);
                }, token);
            if (result is not OkObjectResult) return;
            logger.LogInformation("Removed Listenarr record {BookId} after confirmed Audiobookshelf removal. Files retained", link.BookId);
            Reset();
        }
        if (!previous.SequenceEqual(current))
        {
            var temp = state + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(new Baseline(mapping, current)), token);
            File.Move(temp, state, true);
        }
        if (!_reported)
        {
            logger.LogInformation("Audiobookshelf removal sync watching {Count} verified recordings", current.Length);
            _reported = true;
        }
    }
}
