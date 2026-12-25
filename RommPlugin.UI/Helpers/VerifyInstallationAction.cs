using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using RommPlugin.Core;
using RommPlugin.Core.Locale;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using RommPlugin.Core.Storage;

namespace RommPlugin.UI.Helpers
{
    /// <summary>
    /// One game selected in the Game Manager for "Verify Installation".
    /// </summary>
    public sealed class VerifyInstallationTarget
    {
        public int GameId { get; set; }
        public string Title { get; set; }
    }

    /// <summary>
    /// Per-game verification outcome.
    /// </summary>
    public sealed class VerifyInstallationResult
    {
        public int GameId { get; set; }
        public string Title { get; set; }
        public InstallationFixResult Fix { get; set; }
        public string Error { get; set; }
        public string CleanupWarning { get; set; }
    }

    /// <summary>
    /// Game Manager "Verify Installation": checks and repairs only the selected
    /// game(s), then removes leftover artifacts explicitly tied to those games'
    /// Failed/Cancelled queue rows. Never scans or deletes another game's files.
    /// </summary>
    public static class VerifyInstallationAction
    {
        /// <summary>
        /// Runs the per-game action for <paramref name="targets"/> with shared
        /// confirmation/summary and the same single-flight gate as Fix Installation.
        /// Each selected game is processed individually.
        /// </summary>
        public static IReadOnlyList<VerifyInstallationResult> RunInteractive(
            IList<VerifyInstallationTarget> targets,
            IWin32Window owner = null)
        {
            if (!InstallationMaintenanceGate.TryEnter())
            {
                InstallationMaintenanceSupport.ShowMessage(
                    LocaleManager.Get("verify.busy"), owner);
                return null;
            }

            try
            {
                var normalizedTargets = NormalizeTargets(targets);
                if (normalizedTargets.Count == 0)
                {
                    InstallationMaintenanceSupport.ShowMessage(
                        LocaleManager.Get("verify.no_selection"), owner);
                    return null;
                }

                var settings = RommPluginStorage.Load();
                if (settings == null || string.IsNullOrWhiteSpace(settings.RomsPath))
                {
                    InstallationMaintenanceSupport.ShowMessage(
                        LocaleManager.Get("fix.no_roms_path"), owner);
                    return null;
                }

                var installedService = ServiceLocator.GetServiceOrDefault<IInstalledGamesService>();
                var queueService = ServiceLocator.GetServiceOrDefault<IDownloadQueueService>();
                if (installedService == null)
                {
                    InstallationMaintenanceSupport.ShowMessage(
                        LocaleManager.Get("verify.generic_error"), owner);
                    return null;
                }

                if (!InstallationMaintenanceSupport.TryGetQueueItems(queueService, out var queueItems, out var stateError))
                {
                    RommLogger.LogError("[VerifyInstall] download-state.json unreadable: " + stateError);
                    InstallationMaintenanceSupport.ShowMessage(
                        LocaleManager.Get("progress.state_unreadable"), owner);
                    return null;
                }

                var activeTargets = FindActiveTargets(normalizedTargets, queueItems);
                if (activeTargets.Count > 0)
                {
                    var activeTitles = activeTargets
                        .Select(t => string.IsNullOrWhiteSpace(t.Title) ? t.GameId.ToString() : t.Title);
                    InstallationMaintenanceSupport.ShowMessage(
                        string.Format(LocaleManager.Get("verify.active"), string.Join("\n", activeTitles)),
                        owner);
                    return null;
                }

                var pluginFolder = RommPaths.PluginFolder;
                var previewTotalEntries = 0;
                long previewTotalBytes = 0;
                var previewOptions = InstallationMaintenanceSupport.BuildOrphanOptions(
                    settings.RomsPath, pluginFolder, installedService, queueItems);
                foreach (var target in normalizedTargets)
                {
                    var plan = RommOrphanCleanupPlanner.BuildForGame(previewOptions, target.GameId);
                    previewTotalEntries += plan.TotalEntries;
                    previewTotalBytes += plan.TotalBytes;
                }

                if (previewTotalEntries > 0)
                {
                    var confirmMessage = string.Format(
                        LocaleManager.Get("verify.confirm_cleanup"),
                        normalizedTargets.Count,
                        previewTotalEntries,
                        InstallationMaintenanceSupport.FormatBytes(previewTotalBytes));
                    if (!InstallationMaintenanceSupport.Confirm(confirmMessage, owner))
                        return null;
                }

                var results = new List<VerifyInstallationResult>();
                foreach (var target in normalizedTargets)
                {
                    var title = string.IsNullOrWhiteSpace(target.Title)
                        ? target.GameId.ToString()
                        : target.Title;
                    try
                    {
                        var repair = InstalledRepairAction.RunDetailed(new[] { target.GameId });
                        if (repair == null)
                            throw new InvalidOperationException(LocaleManager.Get("verify.generic_error"));
                        var fix = new InstallationFixResult
                        {
                            Wrapper = repair.Wrapper ?? new LegacyWrapperRepairSummary(),
                            Flags = repair.Flags ?? new InstallFlagRepairSummary(),
                        };

                        string cleanupWarning = null;
                        if (InstallationMaintenanceSupport.TryGetQueueItems(queueService, out var freshQueue, out stateError))
                        {
                            var freshOptions = InstallationMaintenanceSupport.BuildOrphanOptions(
                                settings.RomsPath, pluginFolder, installedService, freshQueue);
                            var leftoverPlan = RommOrphanCleanupPlanner.BuildForGame(freshOptions, target.GameId);
                            var cleanup = RommOrphanCleanupPlanner.Execute(
                                leftoverPlan, settings.RomsPath, pluginFolder, dryRun: false);
                            fix.OrphansRemoved = cleanup.TotalRemoved;
                            fix.OrphanBytesFreed = cleanup.BytesFreed;
                        }
                        else
                        {
                            fix.OrphanCleanupSkipped = true;
                            cleanupWarning = LocaleManager.Get("verify.cleanup_state_unreadable");
                            RommLogger.LogError("[VerifyInstall] cleanup skipped for game " + target.GameId + ": " + stateError);
                        }

                        RommLogger.Log(
                            $"[VerifyInstall] Game {target.GameId} '{title}': " +
                            $"repaired={fix.Repaired}, failed={fix.Failed}, requeued={fix.Requeued}, " +
                            $"orphansRemoved={fix.OrphansRemoved}, bytesFreed={fix.OrphanBytesFreed}");

                        results.Add(new VerifyInstallationResult
                        {
                            GameId = target.GameId,
                            Title = title,
                            Fix = fix,
                            CleanupWarning = cleanupWarning,
                        });
                    }
                    catch (Exception ex)
                    {
                        RommLogger.LogError($"[VerifyInstall] Game {target.GameId} '{title}' error: {ex.Message}");
                        results.Add(new VerifyInstallationResult
                        {
                            GameId = target.GameId,
                            Title = title,
                            Error = ex.Message,
                        });
                    }
                }

                InstallationMaintenanceSupport.ShowMessage(string.Format(
                    LocaleManager.Get("verify.done"), FormatSummary(results)), owner);
                return results;
            }
            catch (Exception ex)
            {
                RommLogger.LogException(ex);
                InstallationMaintenanceSupport.ShowMessage(
                    LocaleManager.Get("verify.generic_error"), owner);
                return null;
            }
            finally
            {
                InstallationMaintenanceGate.Exit();
            }
        }

        /// <summary>
        /// Drops null entries and duplicate game ids while preserving order.
        /// </summary>
        internal static List<VerifyInstallationTarget> NormalizeTargets(
            IEnumerable<VerifyInstallationTarget> targets)
        {
            var result = new List<VerifyInstallationTarget>();
            if (targets == null)
                return result;

            var seen = new HashSet<int>();
            foreach (var target in targets)
            {
                if (target == null || !seen.Add(target.GameId))
                    continue;
                result.Add(target);
            }
            return result;
        }

        /// <summary>
        /// Targets that are actively downloading/installing/uninstalling right
        /// now. Terminal rows (Failed, Cancelled, Installed, Completed) do not
        /// block verification.
        /// </summary>
        internal static List<VerifyInstallationTarget> FindActiveTargets(
            IEnumerable<VerifyInstallationTarget> targets,
            IEnumerable<DownloadItem> queueItems)
        {
            var result = new List<VerifyInstallationTarget>();
            if (targets == null)
                return result;

            var items = queueItems?.Where(i => i != null).ToList() ?? new List<DownloadItem>();
            foreach (var target in targets)
            {
                if (target == null)
                    continue;
                if (items.Any(i => i.GameId == target.GameId
                    && InstallationMaintenanceSupport.IsActiveStatus(i.Status)))
                {
                    result.Add(target);
                }
            }
            return result;
        }

        /// <summary>
        /// Builds the combined per-game result lines shown after verification.
        /// </summary>
        internal static string FormatSummary(IEnumerable<VerifyInstallationResult> results)
        {
            var lines = new StringBuilder();
            if (results == null)
                return "";

            foreach (var result in results)
            {
                if (result == null)
                    continue;
                if (lines.Length > 0)
                    lines.AppendLine();

                var title = string.IsNullOrWhiteSpace(result.Title)
                    ? result.GameId.ToString()
                    : result.Title;

                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    lines.Append(string.Format(
                        LocaleManager.Get("verify.error"), title, result.Error));
                    continue;
                }

                var fix = result.Fix ?? new InstallationFixResult();
                if (fix.Failed > 0)
                {
                    lines.Append(fix.TotalAdjustments > 0
                        ? string.Format(LocaleManager.Get("verify.partial"), title, fix.TotalAdjustments, fix.Failed)
                        : string.Format(LocaleManager.Get("verify.failed"), title, fix.Failed));
                }
                else if (fix.TotalAdjustments > 0)
                {
                    lines.Append(string.Format(
                        LocaleManager.Get("verify.fixed"), title, fix.TotalAdjustments));
                }
                else
                {
                    lines.Append(string.Format(LocaleManager.Get("verify.ok"), title));
                }

                if (!string.IsNullOrWhiteSpace(result.CleanupWarning))
                    lines.Append(" " + result.CleanupWarning);
            }

            return lines.ToString();
        }
    }
}
