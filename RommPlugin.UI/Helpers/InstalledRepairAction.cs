using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using RommPlugin.Core;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using RommPlugin.Core.Storage;
using Unbroken.LaunchBox.Plugins;
using Unbroken.LaunchBox.Plugins.Data;

namespace RommPlugin.UI.Helpers
{
    /// <summary>
    /// Result of the shared installation repair (wrapper archives + LaunchBox flags).
    /// </summary>
    public sealed class InstallationRepairResult
    {
        /// <summary>Legacy wrapper archive / record repair summary.</summary>
        public LegacyWrapperRepairSummary Wrapper { get; set; }

        /// <summary>LaunchBox installed-flag reconciliation summary.</summary>
        public InstallFlagRepairSummary Flags { get; set; }
    }

    /// <summary>
    /// Shared installation repair: unwraps legacy RomM wrapper archives,
    /// reconciles installed records, platform XMLs and queue state, then runs
    /// the shared LaunchBox flag repair. Idempotent, backs up modified files
    /// before writing and optionally scopes the pass to selected games.
    /// </summary>
    public static class InstalledRepairAction
    {
        /// <summary>
        /// Runs the idempotent wrapper repair and flag reconciliation without UI prompts.
        /// </summary>
        public static LegacyWrapperRepairSummary Run(IWin32Window owner = null)
        {
            var result = RunDetailed();
            return result?.Wrapper;
        }

        /// <summary>
        /// Runs the full repair without UI prompts, optionally limited to
        /// <paramref name="gameIds"/>. Returns null only when the installed-games
        /// service is unavailable.
        /// </summary>
        public static InstallationRepairResult RunDetailed(IEnumerable<int> gameIds = null)
        {
            var installedService = ServiceLocator.GetService<IInstalledGamesService>();
            var queueService = ServiceLocator.GetService<IDownloadQueueService>();
            if (installedService == null) return null;

            var pluginFolder = RommPaths.PluginFolder;
            var file = new InstalledGamesFile
            {
                // Pass every record (including uninstalled ones): the runner
                // writes this same object back to installed-games.json, and
                // filtering here would drop history from the file.
                Games = installedService.GetAll().ToList()
            };

            var scope = gameIds == null ? null : new HashSet<int>(gameIds);
            var gamesById = new Dictionary<int, IGame>();
            var launchBoxDirty = false;
            try
            {
                foreach (var game in PluginHelper.DataManager.GetAllGames())
                {
                    if (game?.Platform == null
                        || !game.Platform.StartsWith(RommConstants.PlatformPrefix))
                        continue;
                    var value = game.GetAllCustomFields()
                        .FirstOrDefault(f => f.Name == GameCustomFields.GameId)?.Value;
                    if (int.TryParse(value, out var id)
                        && (scope == null || scope.Contains(id))
                        && !gamesById.ContainsKey(id))
                        gamesById[id] = game;
                }
            }
            catch (Exception ex)
            {
                RommLogger.LogError("[WrapperRepair] Could not read LaunchBox games for in-memory sync: " + ex.Message);
            }

            var summary = LegacyWrapperRepairRunner.RepairAll(
                file,
                dryRun: false,
                log: message => RommLogger.Log("[WrapperRepair] " + message),
                pluginFolder: pluginFolder,
                onApplicationPathChanged: (gameId, applicationPath) =>
                {
                    if (!gamesById.TryGetValue(gameId, out var game))
                        return;

                    if (!string.Equals(game.ApplicationPath, applicationPath, StringComparison.OrdinalIgnoreCase))
                    {
                        game.ApplicationPath = applicationPath;
                        launchBoxDirty = true;
                    }

                    if (game.Installed != true)
                    {
                        game.Installed = true;
                        launchBoxDirty = true;
                    }
                },
                gameIds: gameIds);

            if (launchBoxDirty)
            {
                // LaunchBox keeps its games in memory and saves them on exit:
                // push the repaired ApplicationPath into that same instance so
                // it cannot overwrite the XML edits with stale values.
                try
                {
                    PluginHelper.DataManager.Save();
                }
                catch (Exception ex)
                {
                    RommLogger.LogError("[WrapperRepair] Could not save LaunchBox data after repair: " + ex.Message);
                }
            }

            // The flag pass also aligns stale in-memory/on-disk queue paths
            // (including paths just renamed by the wrapper repair) without
            // discarding terminal rows through a full LoadState.
            var flags = InstallFlagRepairRunner.RepairAll(installedService, queueService, gameIds);
            return new InstallationRepairResult
            {
                Wrapper = summary,
                Flags = flags,
            };
        }
    }
}
