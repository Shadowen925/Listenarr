using Listenarr.Domain.Audiobooks.Enumerations;
using Listenarr.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Listenarr.Infrastructure.Persistence;

public sealed partial class FileRenameRecoveryReconciler
{
    // Copy journals have no source retirement or audiobook path update to replay.
    // Only settle the failed verification when the published companion itself
    // matches the original proof beside a registered file of the same book.
    private async Task ReconcileCompanionCopiesAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var copies = await db.FileMutationJournals
            .Where(j => j.Action == FileAction.Copy
                && j.ProtocolVersion == FileMutationProtocol.Current
                && j.AudiobookId != null
                && j.AudiobookFileId == FileMutationOwner.RegistrationCompanionFile
                && j.State == FileMutationJournalState.NeedsAttention
                && j.Error == FileMutationJournalRecoveryPolicy.RegisteredTargetIdentityMismatch
                && j.SourceLength > 0 && j.SourceSha256 != null)
            .ToListAsync(cancellationToken);

        foreach (var copy in copies)
        {
            var directory = Path.GetDirectoryName(copy.DestinationPath);
            if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory)
                || copy.SourceSha256?.Length != 64)
            {
                continue;
            }

            var paths = await db.AudiobookFiles.AsNoTracking()
                .Where(f => f.AudiobookId == copy.AudiobookId && f.PathIdentityState == PathIdentityState.Valid)
                .Select(f => f.CanonicalPath)
                .ToListAsync(cancellationToken);
            if (!paths.Any(path => Path.GetDirectoryName(path) == directory)
                || await db.AudiobookFiles.AnyAsync(f => f.CanonicalPath == copy.DestinationPath, cancellationToken))
            {
                continue;
            }

            try
            {
                using var parent = PinnedDirectoryCreation.OpenPinnedHierarchyNoFollow(
                    directory, createMissing: false);
                using var target = parent.OpenExistingFileForStableRead(Path.GetFileName(copy.DestinationPath));
                using var stream = target.OpenIndependentReadStream(bufferSize: 128 * 1024, asynchronous: false);
                if (stream.Length != copy.SourceLength
                    || !string.Equals(Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(
                        stream, cancellationToken)), copy.SourceSha256, StringComparison.OrdinalIgnoreCase)
                    || !target.VisiblePathMatches() || !parent.VisiblePathMatches())
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or InvalidOperationException
                or ArgumentException or NotSupportedException)
            {
                logger.LogDebug(ex, "Companion copy {OperationId} still needs verification", copy.OperationId);
                continue;
            }

            copy.State = FileMutationJournalState.Completed;
            copy.Error = null;
            copy.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Verified previously interrupted companion copy {OperationId}", copy.OperationId);
        }
    }
}
