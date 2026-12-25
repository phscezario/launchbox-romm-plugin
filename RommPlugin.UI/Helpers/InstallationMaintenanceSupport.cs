using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Locale;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using RommPlugin.Core.Storage;
using RommPlugin.UI.Forms;

namespace RommPlugin.UI.Helpers
{
    /// <summary>
    /// Shared helpers for the unified installation maintenance actions.
    /// </summary>
    internal static class InstallationMaintenanceSupport
    {
        /// <summary>
        /// Statuses that mean a transfer/install is actively using the ROMs
        /// folder (Downloading, WaitingInstall, WaitingUninstall). Terminal rows
        /// (Failed, Cancelled, Installed, Completed) and idle queues are safe to
        /// inspect while a repair/cleanup pass runs.
        /// </summary>
        public static bool IsActiveStatus(DownloadStatus status)
        {
            return RommCleanupCoordinator.IsActiveTransferStatus(status);
        }

        /// <summary>
        /// True when any queue item is actively downloading/installing.
        /// </summary>
        public static bool HasActiveWork(IEnumerable<DownloadItem> items)
        {
            return RommCleanupCoordinator.HasActiveWork(items);
        }

        /// <summary>
        /// Reads the current queue from memory (authoritative in-process) or,
        /// when the service is unavailable, from the persisted state file. Never
        /// treats an unreadable state file as an empty queue.
        /// </summary>
        public static bool TryGetQueueItems(
            IDownloadQueueService queueService,
            out IReadOnlyList<DownloadItem> items,
            out string error)
        {
            items = Array.Empty<DownloadItem>();
            error = null;

            if (queueService != null)
            {
                try
                {
                    items = queueService.Items ?? Array.Empty<DownloadItem>();
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            var read = DownloadStateIO.Read(RommPaths.DownloadStateFile);
            if (!read.Success)
            {
                error = read.Error;
                return false;
            }

            items = read.Missing
                ? (IReadOnlyList<DownloadItem>)Array.Empty<DownloadItem>()
                : read.Items;
            return true;
        }

        public static OrphanCleanupOptions BuildOrphanOptions(
            string romsPath,
            string pluginFolder,
            IInstalledGamesService installedService,
            IReadOnlyList<DownloadItem> queueItems)
        {
            return new OrphanCleanupOptions
            {
                RomsRoot = romsPath,
                PluginFolder = pluginFolder,
                QueueItems = queueItems ?? Array.Empty<DownloadItem>(),
                InstalledRecords = installedService?.GetAll() ?? (IReadOnlyList<InstalledGameRecord>)Array.Empty<InstalledGameRecord>(),
            };
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024)
                return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024L * 1024)
                return $"{bytes / (1024.0 * 1024):F1} MB";
            if (bytes >= 1024)
                return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }

        public static void AppendPlanPreview(StringBuilder builder, OrphanCleanupPlan plan, int maxEntries = 15)
        {
            if (builder == null || plan == null || plan.TotalEntries == 0)
                return;

            foreach (var entry in plan.Entries.OrderByDescending(e => e.Bytes).Take(maxEntries))
                builder.AppendLine($"[{entry.Reason}] {FormatBytes(entry.Bytes)}  {entry.Path}");

            if (plan.TotalEntries > maxEntries)
                builder.AppendLine($"... {plan.TotalEntries - maxEntries} more");
        }

        public static void ShowMessage(string message, IWin32Window owner = null)
        {
            using (var form = new ConfirmForm(message))
                form.ShowDialog(owner);
        }

        public static bool Confirm(string message, IWin32Window owner = null)
        {
            using (var form = new ConfirmForm(message))
                return form.ShowDialog(owner) == DialogResult.OK;
        }
    }
}
