using Microsoft.AspNetCore.Mvc;

namespace Listenarr.Api.Features.Library
{
    public sealed partial class LibraryDeleteWorkflow
    {
        internal Task<IActionResult> RemoveFromShelfAsync(
            int id,
            Func<Audiobook, Task<bool>> stillMatches,
            CancellationToken cancellationToken) =>
            _filesystemMutationCoordinator.ExecuteExclusiveAsync(
                globalToken => _audiobookOperationCoordinator.ExecuteExclusiveAsync<IActionResult>(
                    id,
                    async token =>
                    {
                        var book = await _audiobookRepository.GetByIdSnapshotAsync(id, token);
                        if (book == null || !await stillMatches(book) || await GetActiveDeletionIntentAsync(id, token) != null)
                            return new ConflictResult();
                        return await DeleteCoreAsync(id, false, false, token);
                    },
                    globalToken),
                cancellationToken);
    }
}
