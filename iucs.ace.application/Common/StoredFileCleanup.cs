using System.Text.RegularExpressions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Resources;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Repository;
using Microsoft.Extensions.Logging;

namespace iucs.ace.application.Common
{
    public static class StoredFileCleanup
    {
        // What the storage itself names an upload; an external URL or a hand-typed path never matches.
        private static readonly Regex OwnKey = new(@"\A[0-9a-f]{32}\.[a-z0-9]{2,5}\z", RegexOptions.Compiled);

        /// <summary>
        /// Deletes one of this app's own uploads once nothing points at it any more. Call after the
        /// database change is committed. Never throws, and keeps the file whenever that is in doubt.
        /// </summary>
        public static async Task DeleteIfUnusedAsync(this IFileStorage storage, IUnitOfWork unitOfWork, string? key, ILogger? logger)
        {
            if (key is null || !OwnKey.IsMatch(key))
            {
                return;
            }

            try
            {
                if (await IsUsedAsync(unitOfWork, key))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Could not check whether stored file {FileKey} is still used; it was kept.", key);
                return;
            }

            await storage.DeleteStoredFilesAsync([key], logger);
        }

        // Contains, not equals: a row may hold a full link to the same file.
        private static async Task<bool> IsUsedAsync(IUnitOfWork unitOfWork, string key) =>
            await unitOfWork.Repository<Resource>().ExistsAsync(r => r.FileUrl.Contains(key))
            || await unitOfWork.Repository<SessionRecording>().ExistsAsync(r => r.StorageUrl.Contains(key))
            || await unitOfWork.Repository<PersonalRoomRecording>().ExistsAsync(r => r.StorageUrl.Contains(key))
            || await unitOfWork.Repository<SessionPresentation>().ExistsAsync(p => p.StorageUrl.Contains(key))
            || await unitOfWork.Repository<StudentDocument>().ExistsAsync(d => d.FileKey.Contains(key));

        /// <summary>Call after the database change is committed. A file that cannot be removed is
        /// logged for manual removal rather than failing the finished operation.</summary>
        public static async Task DeleteStoredFilesAsync(this IFileStorage storage, IEnumerable<string> keys, ILogger? logger)
        {
            foreach (var key in keys)
            {
                try
                {
                    await storage.DeleteAsync(key, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Could not delete stored file {FileKey}; remove it by hand.", key);
                }
            }
        }
    }
}
