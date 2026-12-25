using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;

namespace RommPlugin.Core.Services
{
    /// <summary>
    /// Identifies which automatic cleanup policy (if any) should run.
    /// </summary>
    public enum RommCleanupTrigger
    {
        /// <summary>LaunchBox startup completed.</summary>
        Startup,

        /// <summary>A sync finished.</summary>
        AfterSync,

        /// <summary>A game install finished (handled scoped by the installer).</summary>
        AfterInstall,
    }

    /// <summary>
    /// Runs conservative orphan sweeps triggered by install, startup or sync.
    /// Only plugin-owned temp artifacts are touched; failed download payloads
    /// stay available for retry and are removed by the explicit Fix Installation
    /// flow. Sweeps never overlap and are skipped while a download/install
    /// is actively using the ROMs folder.
    /// </summary>
    public static class RommCleanupCoordinator
    {
        private static readonly object _gate = new object();
        private static int _running;
        private static DateTime _lastAutomaticRunUtc = DateTime.MinValue;

        /// <summary>Minimum spacing between two automatic sweeps.</summary>
        public static readonly TimeSpan AutomaticCoalesceWindow = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Returns whether the given trigger is enabled in the settings.
        /// </summary>
        public static bool IsEnabled(RommPluginSettings settings, RommCleanupTrigger trigger)
        {
            if (settings == null)
                return false;

            switch (trigger)
            {
                case RommCleanupTrigger.Startup:
                    return settings.CleanupOnStartup;
                case RommCleanupTrigger.AfterSync:
                    return settings.CleanupAfterSync;
                case RommCleanupTrigger.AfterInstall:
                    return settings.CleanupAfterInstall;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Runs a conservative orphan sweep when the trigger is enabled, the
        /// queue is idle and no other sweep is running. Returns null when the
        /// sweep was skipped.
        /// </summary>
        /// <param name="settings">Current plugin settings.</param>
        /// <param name="queue">Download queue, used to protect live .part files and to detect active work.</param>
        /// <param name="pluginFolder">Plugin folder (for download-state temp files).</param>
        /// <param name="trigger">Trigger being handled, for logging.</param>
        /// <param name="force">Bypass the automatic coalescing window (tests/manual callers).</param>
        public static OrphanCleanupResult RunAutomatic(
            RommPluginSettings settings,
            IDownloadQueueService queue,
            string pluginFolder,
            RommCleanupTrigger trigger,
            bool force = false)
        {
            IReadOnlyList<DownloadItem> items;
            try
            {
                items = queue?.Items ?? (IReadOnlyList<DownloadItem>)Array.Empty<DownloadItem>();
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[Cleanup] trigger={trigger}: could not read the queue ({ex.Message}); sweep skipped");
                return null;
            }

            return RunAutomatic(settings, items, pluginFolder, trigger, force);
        }

        /// <summary>
        /// Runs a conservative orphan sweep for an already captured queue snapshot.
        /// </summary>
        public static OrphanCleanupResult RunAutomatic(
            RommPluginSettings settings,
            IReadOnlyList<DownloadItem> queueItems,
            string pluginFolder,
            RommCleanupTrigger trigger,
            bool force = false)
        {
            if (!IsEnabled(settings, trigger))
                return null;

            if (string.IsNullOrWhiteSpace(settings.RomsPath))
            {
                RommLogger.Log($"[Cleanup] trigger={trigger}: ROMs path is not configured; sweep skipped");
                return null;
            }

            if (HasActiveWork(queueItems))
            {
                RommLogger.Log($"[Cleanup] trigger={trigger}: download/install in progress; sweep skipped");
                return null;
            }

            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                RommLogger.Log($"[Cleanup] trigger={trigger}: another sweep is running; skipped");
                return null;
            }

            try
            {
                lock (_gate)
                {
                    if (!force
                        && _lastAutomaticRunUtc != DateTime.MinValue
                        && DateTime.UtcNow - _lastAutomaticRunUtc < AutomaticCoalesceWindow)
                    {
                        RommLogger.Log($"[Cleanup] trigger={trigger}: ran recently; skipped");
                        return null;
                    }

                    _lastAutomaticRunUtc = DateTime.UtcNow;
                }

                var knownPartFiles = (queueItems ?? Array.Empty<DownloadItem>())
                    .Where(i => i != null && !string.IsNullOrWhiteSpace(i.PartFilePath))
                    .Select(i => i.PartFilePath)
                    .ToList();

                RommLogger.Log($"[Cleanup] trigger={trigger}: starting conservative sweep");
                var result = RommOrphanCleanupService.CleanFull(
                    settings.RomsPath,
                    pluginFolder,
                    knownPartFiles);

                RommLogger.Log(
                    $"[Cleanup] trigger={trigger}: removed {result.TotalRemoved} orphan(s), " +
                    $"{result.BytesFreed} byte(s) freed");
                return result;
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[Cleanup] trigger={trigger}: sweep failed: {ex}");
                return null;
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        /// <summary>
        /// True when a download or install is actively writing to the ROMs folder.
        /// Pending items waiting for a retry/start and paused transfers do not
        /// block a sweep, because their .part files are protected explicitly.
        /// </summary>
        public static bool IsActiveTransferStatus(DownloadStatus status)
        {
            return status == DownloadStatus.Downloading
                || status == DownloadStatus.WaitingInstall
                || status == DownloadStatus.WaitingUninstall;
        }

        /// <summary>
        /// True when any item in the snapshot is actively downloading or
        /// installing/uninstalling.
        /// </summary>
        public static bool HasActiveWork(IEnumerable<DownloadItem> items)
        {
            if (items == null)
                return false;

            return items.Any(i => i != null && IsActiveTransferStatus(i.Status));
        }

        private static bool HasActiveWork(IReadOnlyList<DownloadItem> items)
        {
            return HasActiveWork((IEnumerable<DownloadItem>)items);
        }
    }
}
