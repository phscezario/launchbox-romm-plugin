using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Newtonsoft.Json;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Locale;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using RommPlugin.Core.Storage;
using RommPlugin.UI.Forms;
using Unbroken.LaunchBox.Plugins;

namespace RommPlugin.MenuItems.Buttons
{
    /// <summary>
    /// Menu item that removes orphan files left behind by failed downloads and
    /// interrupted extractions. Shows a preview and asks for confirmation before
    /// deleting anything.
    /// </summary>
    public class RommCleanOrphansMenuItem : RommMenuItem, ISystemMenuItemPlugin
    {
        /// <inheritdoc/>
        public override string Caption => LocaleManager.Get("menu.clean_orphans");

        /// <inheritdoc/>
        public override void OnSelected()
        {
            try
            {
                var settings = RommPluginStorage.Load();
                if (settings == null || string.IsNullOrWhiteSpace(settings.RomsPath))
                {
                    ShowMessage(LocaleManager.Get("cleanup.no_roms_path"));
                    return;
                }

                var pluginFolder = RommPaths.PluginFolder;
                var items = ReadQueueItems(pluginFolder);
                var records = ReadInstalledRecords(pluginFolder);

                var plan = RommOrphanCleanupPlanner.Build(new OrphanCleanupOptions
                {
                    RomsRoot = settings.RomsPath,
                    PluginFolder = pluginFolder,
                    QueueItems = items,
                    InstalledRecords = records,
                });

                if (plan.TotalEntries == 0)
                {
                    ShowMessage(LocaleManager.Get("cleanup.none"));
                    return;
                }

                var preview = new StringBuilder();
                preview.AppendLine(string.Format(
                    LocaleManager.Get("cleanup.confirm"),
                    plan.TotalEntries,
                    FormatBytes(plan.TotalBytes)));
                preview.AppendLine();

                foreach (var entry in plan.Entries.OrderByDescending(e => e.Bytes).Take(15))
                {
                    preview.AppendLine($"[{entry.Reason}] {FormatBytes(entry.Bytes)}  {entry.Path}");
                }

                if (plan.TotalEntries > 15)
                    preview.AppendLine($"... {plan.TotalEntries - 15} more");

                if (ShowConfirm(preview.ToString()) != DialogResult.OK)
                    return;

                var result = RommOrphanCleanupPlanner.Execute(
                    plan, settings.RomsPath, pluginFolder, dryRun: false);

                RommLogger.Log($"[Cleanup] Menu cleanup removed {result.TotalRemoved} path(s), {result.BytesFreed} byte(s)");

                ShowMessage(string.Format(
                    LocaleManager.Get("cleanup.done"),
                    result.TotalRemoved,
                    FormatBytes(result.BytesFreed)));
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[RommPlugin] CleanOrphans error: {ex}");
                ShowMessage(ex.Message);
            }
        }

        private static System.Collections.Generic.List<DownloadItem> ReadQueueItems(string pluginFolder)
        {
            try
            {
                var path = Path.Combine(pluginFolder, RommConstants.DownloadStateFile);
                if (!File.Exists(path))
                    return new System.Collections.Generic.List<DownloadItem>();

                var state = JsonConvert.DeserializeObject<DownloadState>(File.ReadAllText(path));
                return state?.Items ?? new System.Collections.Generic.List<DownloadItem>();
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[Cleanup] Could not read download state: {ex.Message}");
                return new System.Collections.Generic.List<DownloadItem>();
            }
        }

        private static System.Collections.Generic.List<InstalledGameRecord> ReadInstalledRecords(string pluginFolder)
        {
            try
            {
                var path = Path.Combine(pluginFolder, RommConstants.InstalledGamesFile);
                if (!File.Exists(path))
                    return new System.Collections.Generic.List<InstalledGameRecord>();

                var file = JsonConvert.DeserializeObject<InstalledGamesFile>(File.ReadAllText(path));
                return file?.Games ?? new System.Collections.Generic.List<InstalledGameRecord>();
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[Cleanup] Could not read installed games: {ex.Message}");
                return new System.Collections.Generic.List<InstalledGameRecord>();
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024)
                return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024L * 1024)
                return $"{bytes / (1024.0 * 1024):F1} MB";
            if (bytes >= 1024)
                return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }

        private static DialogResult ShowConfirm(string message)
        {
            using (var form = new ConfirmForm(message))
                return form.ShowDialog();
        }

        private static void ShowMessage(string message)
        {
            using (var form = new ConfirmForm(message))
                form.ShowDialog();
        }
    }
}
