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
    /// Combined outcome of a global Fix Installation pass.
    /// </summary>
    public sealed class InstallationFixResult
    {
        /// <summary>Legacy wrapper archive / record repair summary.</summary>
        public LegacyWrapperRepairSummary Wrapper { get; set; } = new LegacyWrapperRepairSummary();

        /// <summary>LaunchBox installed-flag reconciliation summary.</summary>
        public InstallFlagRepairSummary Flags { get; set; } = new InstallFlagRepairSummary();

        /// <summary>Number of orphan paths removed.</summary>
        public int OrphansRemoved { get; set; }

        /// <summary>Bytes freed by orphan removal.</summary>
        public long OrphanBytesFreed { get; set; }

        /// <summary>True when the post-repair orphan sweep was skipped.</summary>
        public bool OrphanCleanupSkipped { get; set; }

        /// <summary>Installations repaired (wrappers/records/XMLs/flags).</summary>
        public int Repaired =>
            (Wrapper?.Repaired ?? 0)
            + (Flags?.Repaired ?? 0)
            + (Flags?.RecordsRepaired ?? 0)
            + (Flags?.QueueRepaired ?? 0)
            + (Flags?.Cleared ?? 0);

        /// <summary>Wrapper repairs that failed.</summary>
        public int Failed => Wrapper?.Failed ?? 0;

        /// <summary>Games re-queued because their files were missing.</summary>
        public int Requeued => Flags?.Requeued ?? 0;

        /// <summary>Total changes made (repairs, requeues and removed orphans).</summary>
        public int TotalAdjustments => Repaired + Requeued + OrphansRemoved;
    }

    /// <summary>
    /// Global "Fix Installation": repairs legacy wrappers/records/XMLs/state,
    /// reconciles LaunchBox flags, then cleans orphans using the freshly repaired
    /// queue and installed records. One preview/confirmation and one summary;
    /// single-flight and idempotent.
    /// </summary>
    public static class FixInstallationAction
    {
        /// <summary>
        /// Prompts for confirmation and runs the combined repair + orphan cleanup.
        /// </summary>
        public static InstallationFixResult RunInteractive(IWin32Window owner = null)
        {
            if (!InstallationMaintenanceGate.TryEnter())
            {
                InstallationMaintenanceSupport.ShowMessage(
                    LocaleManager.Get("fix.busy"), owner);
                return null;
            }

            try
            {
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
                        LocaleManager.Get("fix.error"), owner);
                    return null;
                }

                if (!InstallationMaintenanceSupport.TryGetQueueItems(queueService, out var queueItems, out var stateError))
                {
                    RommLogger.LogError("[FixInstall] download-state.json unreadable: " + stateError);
                    InstallationMaintenanceSupport.ShowMessage(
                        LocaleManager.Get("progress.state_unreadable"), owner);
                    return null;
                }

                if (queueItems.Any(i => i != null && InstallationMaintenanceSupport.IsActiveStatus(i.Status)))
                {
                    InstallationMaintenanceSupport.ShowMessage(
                        LocaleManager.Get("fix.active"), owner);
                    return null;
                }

                var pluginFolder = RommPaths.PluginFolder;
                var previewFile = new InstalledGamesFile
                {
                    Games = installedService.GetAll().ToList()
                };
                var previewWrapper = LegacyWrapperRepairRunner.RepairAll(
                    previewFile,
                    dryRun: true,
                    pluginFolder: pluginFolder);
                var previewFlags = InstallFlagRepairRunner.RepairAll(
                    installedService,
                    queueService,
                    gameIds: null,
                    dryRun: true);
                var previewRepairCount = previewWrapper.WrappersFound + previewFlags.Total;

                var options = InstallationMaintenanceSupport.BuildOrphanOptions(
                    settings.RomsPath, pluginFolder, installedService, queueItems);
                var previewPlan = RommOrphanCleanupPlanner.Build(options);

                if (previewRepairCount == 0 && previewPlan.TotalEntries == 0)
                {
                    InstallationMaintenanceSupport.ShowMessage(
                        LocaleManager.Get("fix.nothing"), owner);
                    return null;
                }

                var message = new StringBuilder();
                message.AppendLine(string.Format(
                    LocaleManager.Get("fix.confirm"),
                    previewPlan.TotalEntries,
                    InstallationMaintenanceSupport.FormatBytes(previewPlan.TotalBytes),
                    previewRepairCount));
                InstallationMaintenanceSupport.AppendPlanPreview(message, previewPlan);

                if (!InstallationMaintenanceSupport.Confirm(message.ToString(), owner))
                    return null;

                var repair = InstalledRepairAction.RunDetailed();
                if (repair == null)
                    throw new InvalidOperationException("Installed-games service unavailable");

                var result = new InstallationFixResult
                {
                    Wrapper = repair.Wrapper ?? new LegacyWrapperRepairSummary(),
                    Flags = repair.Flags ?? new InstallFlagRepairSummary(),
                };

                // Rebuild the cleanup plan after the repair so paths just fixed
                // are protected and freshly re-queued items are respected.
                if (InstallationMaintenanceSupport.TryGetQueueItems(queueService, out var freshQueue, out stateError))
                {
                    var freshOptions = InstallationMaintenanceSupport.BuildOrphanOptions(
                        settings.RomsPath, pluginFolder, installedService, freshQueue);
                    var plan = RommOrphanCleanupPlanner.Build(freshOptions);
                    var cleanup = RommOrphanCleanupPlanner.Execute(
                        plan, settings.RomsPath, pluginFolder, dryRun: false);
                    result.OrphansRemoved = cleanup.TotalRemoved;
                    result.OrphanBytesFreed = cleanup.BytesFreed;
                }
                else
                {
                    result.OrphanCleanupSkipped = true;
                    RommLogger.LogError("[FixInstall] orphan cleanup skipped; download-state.json unreadable: " + stateError);
                }

                RommLogger.Log(
                    $"[FixInstall] repaired={result.Repaired}, failed={result.Failed}, " +
                    $"requeued={result.Requeued}, orphansRemoved={result.OrphansRemoved}, " +
                    $"bytesFreed={result.OrphanBytesFreed}");

                InstallationMaintenanceSupport.ShowMessage(string.Format(
                    LocaleManager.Get("fix.done"),
                    result.Repaired,
                    result.Failed,
                    result.OrphansRemoved,
                    InstallationMaintenanceSupport.FormatBytes(result.OrphanBytesFreed)), owner);
                return result;
            }
            catch (Exception ex)
            {
                RommLogger.LogException(ex);
                InstallationMaintenanceSupport.ShowMessage(
                    LocaleManager.Get("fix.error"), owner);
                return null;
            }
            finally
            {
                InstallationMaintenanceGate.Exit();
            }
        }
    }
}
