using RommPlugin.Core.Services;

namespace RommPlugin.UI.Helpers
{
    /// <summary>
    /// List-only cleanup for the Game Manager's Clear button. Drops completed
    /// queue rows and uninstalled records; disk/orphan cleanup belongs to
    /// Fix Installation and Verify Installation.
    /// </summary>
    public static class GameManagerListClearer
    {
        /// <summary>
        /// Clears completed/failed queue entries and purges uninstalled records
        /// without touching any files on disk.
        /// </summary>
        public static void ClearCompletedAndUninstalled(
            IDownloadQueueService queueService,
            IInstalledGamesService installedService)
        {
            queueService?.ClearCompleted();
            installedService?.RemoveUninstalled();
        }
    }
}
