using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Listenarr.Domain.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Listenarr.Infrastructure.Downloads.Processing;

internal static class RecordingReplacement
{
    private static string Normalize(string? value) =>
        Regex.Replace((value ?? "").ToLowerInvariant(), @"[^\p{L}\p{N}]", "");

    internal static bool Matches(Audiobook book, AudioMetadata data)
    {
        var title = Normalize(book.Title);
        var author = Normalize(book.Authors?.FirstOrDefault());
        var narrator = Normalize(string.Join(", ", book.Narrators ?? []));
        var language = Normalize(data.EmbeddedLanguage);
        var expected = Normalize(book.Language);
        return book.Runtime is > 0 && data.Duration.TotalMinutes > 0
            && Math.Abs(data.Duration.TotalMinutes - book.Runtime.Value) <= Math.Max(1, book.Runtime.Value * .02)
            && title.Length > 0 && (Normalize(data.Album) == title || Normalize(data.Title) == title)
            && author.Length > 0 && (Normalize(data.Artist) == author || Normalize(data.AlbumArtist) == author)
            && narrator.Length > 0 && Normalize(data.EmbeddedNarrator) == narrator
            && (string.IsNullOrWhiteSpace(data.Asin) || string.Equals(book.Asin, data.Asin, StringComparison.OrdinalIgnoreCase))
            && (language.Length == 0 || expected == language ||
                (language is "en" or "eng" or "english" && expected is "en" or "eng" or "english"))
            && (data.EmbeddedAbridged == book.Abridged || (!book.Abridged && data.EmbeddedAbridged == null));
    }

    internal static async Task<ImportResult> PublishAsync(IServiceProvider services, Audiobook book,
        string version, IEnumerable<string> files, CancellationToken ct)
    {
        var audio = files.Where(FileUtils.IsAudioFile).ToArray();
        var repository = services.GetRequiredService<IAudiobookFileRepository>();
        var rows = await repository.GetByAudiobookIdAsync(book.Id, ct);
        if (!book.Monitored || audio.Length != 1 || rows.Count != 1 ||
            RecordingSnapshot.FromFiles(rows).Version != version ||
            string.IsNullOrWhiteSpace(rows[0].PhysicalObjectIdentity))
            throw new InvalidOperationException("Replacement held. Check the original recording and track count.");

        var row = rows[0];
        var resolved = await services.GetRequiredService<IAudiobookFilePathIdentityResolver>()
            .ResolveAsync(book, row.Path ?? "", ct);
        var path = resolved.CanonicalPath;
        if (resolved.State != PathIdentityState.Valid || string.IsNullOrEmpty(path) ||
            !string.Equals(Path.GetExtension(path), Path.GetExtension(audio[0]), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Replacement held. Library path or format needs review.");

        var key = Guid.NewGuid().ToString("N");
        var stage = path + "." + key + ".pending";
        var backup = path + "." + key + ".previous";
        var service = services.GetRequiredService<IAudiobookFileService>();
        var probe = services.GetRequiredService<IFfmpegService>();
        var created = false;
        try
        {
            using var original = PinnedAudiobookFileRegistrationLease.Open(path, row.PhysicalObjectIdentity);
            if (!original.MatchesCurrentPublication() || new FileInfo(path).Length != row.Size)
                throw new InvalidOperationException("Original recording changed. Review before replacing.");
            byte[] digest;
            await using (var source = File.OpenRead(audio[0]))
            {
                await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    await source.CopyToAsync(output, ct);
                    output.Flush(true);
                }
                source.Position = 0;
                await using var copy = File.OpenRead(stage);
                digest = await SHA256.HashDataAsync(source, ct);
                var copyDigest = await SHA256.HashDataAsync(copy, ct);
                if (!digest.SequenceEqual(copyDigest))
                    throw new InvalidOperationException("Replacement copy did not verify.");
            }
            using var staged = PinnedAudiobookFileRegistrationLease.Open(stage);
            if (!staged.HasDurablePhysicalObjectIdentity || !Matches(book, await probe.RunFfprobeAsync(stage)))
                throw new InvalidOperationException("Replacement held. Recording tags or measured runtime did not confirm the requested edition.");
            if (RecordingSnapshot.FromFiles(await repository.GetByAudiobookIdAsync(book.Id, ct)).Version != version
                || !original.MatchesCurrentPublication() || !staged.MatchesCurrentPublication())
                throw new InvalidOperationException("Recording changed during verification.");
            ct.ThrowIfCancellationRequested();
            // Windows stable-read handles deny rename. Verify both identities again after the swap.
            // ReplaceFile can change the creation timestamp used by Windows file identities.
            if (OperatingSystem.IsWindows())
            {
                staged.Dispose();
                original.Dispose();
            }
            File.Replace(stage, path, backup);
            created = false;
            using var saved = PinnedAudiobookFileRegistrationLease.Open(backup, row.PhysicalObjectIdentity);
            using var published = PinnedAudiobookFileRegistrationLease.Open(path);
            await using (var current = File.OpenRead(path))
            {
                var publishedDigest = await SHA256.HashDataAsync(current, CancellationToken.None);
                if (!publishedDigest.SequenceEqual(digest) || !published.MatchesCurrentPublication())
                    throw new InvalidOperationException("Published recording changed. Original retained in .previous backup.");
            }
            if (!await service.RefreshPhysicalGenerationAsync(book, row.Id, row.PhysicalObjectIdentity,
                published, "RecordingReplacement", CancellationToken.None))
                throw new InvalidOperationException("Replacement registration needs review. Original retained in .previous backup.");
            var result = ImportResult.ImportSuccess(Listenarr.Domain.Audiobooks.Enumerations.FileAction.Copy, audio[0], path, true);
            result.SourceDisposition = ImportSourceDisposition.Retained;
            result.Message = "Recording verified and replaced. Original retained in .previous backup.";
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Recording replacement needs filesystem review. Check for a .previous backup.", e);
        }
        finally
        {
            if (created && File.Exists(stage)) File.Delete(stage);
        }
    }
}
