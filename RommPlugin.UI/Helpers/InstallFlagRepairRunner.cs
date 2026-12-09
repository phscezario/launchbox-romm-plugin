using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using RommPlugin.Core.Storage;
using Unbroken.LaunchBox.Plugins;
using Unbroken.LaunchBox.Plugins.Data;

namespace RommPlugin.UI.Helpers
{
    /// <summary>
    /// Shared installed-flags reconciliation: rewrites LaunchBox-side
    /// ApplicationPath/Installed fields from installed-games records when the
    /// files exist on disk, or re-queues the download when they are gone.
    ///
    /// It also clears "falsely installed" flags on RomM games that have no active
    /// record and whose resolved path does not exist (or is a folder without
    /// <c>_launchbox.json</c>). That state came from older versions that set
    /// <c>Installed = true</c> without validating the extracted content.
    /// Silent (log only); safe to call from startup and from the Game Manager.
    /// </summary>
    public static class InstallFlagRepairRunner
    {
        /// <summary>
        /// Reconciles all active installed-games records with the LaunchBox-side fields.
        /// </summary>
        public static void RepairAll(
            IInstalledGamesService installedService,
            IDownloadQueueService queueService)
        {
            if (installedService == null || queueService == null) return;

            try
            {
                var records = installedService.GetAll()
                    .Where(r => r != null && !r.UninstalledAt.HasValue)
                    .ToList();

                var activeIds = new HashSet<int>(records.Select(r => r.RommGameId));

                var gamesById = new Dictionary<int, IGame>();
                foreach (var game in PluginHelper.DataManager.GetAllGames())
                {
                    if (game == null || game.Platform == null
                        || !game.Platform.StartsWith(RommConstants.PlatformPrefix))
                        continue;

                    var value = game.GetAllCustomFields()
                        .FirstOrDefault(f => f.Name == GameCustomFields.GameId)?.Value;
                    if (int.TryParse(value, out var id) && !gamesById.ContainsKey(id))
                        gamesById[id] = game;
                }

                var repaired = 0;
                var requeued = 0;
                var cleared = 0;
                var changed = false;

                foreach (var record in records)
                {
                    if (!gamesById.TryGetValue(record.RommGameId, out var game))
                    {
                        RommLogger.Log($"[Repair] Game {record.RommGameId} '{record.Title}': not found in LaunchBox, skipped");
                        continue;
                    }

                    var layout = InstallValidation.ParseLayout(record.Layout);
                    var decision = InstallFlagRepairDecider.Decide(
                        record, game.ApplicationPath, game.Installed, layout);

                    if (decision.RepairFields)
                    {
                        if (decision.UpdateApplicationPath)
                            game.ApplicationPath = record.InstalledPath;
                        game.Installed = true;
                        changed = true;
                        repaired++;
                        RommLogger.Log($"[Repair] Game {record.RommGameId} '{record.Title}': LaunchBox flags rewritten (path='{record.InstalledPath}')");
                    }
                    else if (decision.RequeueDownload)
                    {
                        if (string.IsNullOrWhiteSpace(record.FileName) || string.IsNullOrWhiteSpace(record.RemotePath))
                        {
                            RommLogger.Log($"[Repair] Game {record.RommGameId} '{record.Title}': files missing and record has no location info, skipped");
                            continue;
                        }

                        queueService.Enqueue(record.RommGameId, record.Title, record.FileName, record.RemotePath);
                        requeued++;
                        RommLogger.Log($"[Repair] Game {record.RommGameId} '{record.Title}': files missing, re-queued for download");
                    }
                }

                // Games without an active record: heal valid installs and clear
                // false "Installed" flags left by older versions. Without this,
                // a broken install kept showing as installed forever.
                foreach (var pair in gamesById)
                {
                    if (activeIds.Contains(pair.Key))
                        continue;

                    if (ReconcileUnregisteredGame(pair.Key, pair.Value, installedService))
                    {
                        changed = true;
                        cleared++;
                    }
                }

                if (changed)
                    PluginHelper.DataManager.Save();

                if (repaired > 0 || requeued > 0 || cleared > 0)
                    RommLogger.Log($"[Repair] Completed: {repaired} flag(s) rewritten, {requeued} game(s) re-queued, {cleared} stale flag(s) cleared");
            }
            catch (Exception ex)
            {
                RommLogger.LogException(ex);
            }
        }

        /// <summary>
        /// Reconciles a RomM game that has no active installed record. Returns
        /// true when a LaunchBox-side field was changed.
        /// </summary>
        private static bool ReconcileUnregisteredGame(
            int gameId,
            IGame game,
            IInstalledGamesService installedService)
        {
            var remotePath = GetField(game, GameCustomFields.RemotePath);
            var fileName = GetField(game, GameCustomFields.FileName);
            var fileExtension = GetField(game, GameCustomFields.FileExtension);
            var folderFlag = GetField(game, GameCustomFields.IsFolderGame);

            var settings = RommPluginStorage.Load();
            if (settings == null)
                return false;

            if (string.IsNullOrWhiteSpace(remotePath) || string.IsNullOrWhiteSpace(fileName))
            {
                // No location metadata: the only safe action is to clear a flag
                // that points nowhere.
                return ClearIfInvalid(game, null);
            }

            var isFolderGame = InstallValidation.IsFolderGameEffective(
                string.Equals(folderFlag, bool.TrueString, StringComparison.OrdinalIgnoreCase),
                settings.RomsPath,
                remotePath,
                fileName,
                fileExtension);

            var inMemoryPath = game.ApplicationPath;
            if (!string.IsNullOrWhiteSpace(inMemoryPath)
                && (File.Exists(inMemoryPath) || Directory.Exists(inMemoryPath)))
            {
                // Already points at real content; trust it.
                return false;
            }

            var installedPath = InstallValidation.ResolveInstalledPath(
                settings.RomsPath, remotePath, fileName, isFolderGame);

            var layout = isFolderGame
                ? GameLayout.FolderGame
                : (GameLayoutDecider.HasArchiveExtension(installedPath)
                    ? GameLayout.RomArchive
                    : GameLayout.RomFile);

            if (!InstallValidation.IsInstalledPathValid(installedPath, layout))
                return ClearIfInvalid(game, null);

            // Valid content on disk but missing/incorrect LaunchBox fields:
            // repair them and adopt the record so uninstall keeps working.
            game.ApplicationPath = installedPath;
            game.Installed = true;

            if (installedService.GetByGameId(gameId) == null)
            {
                installedService.MarkInstalled(new InstalledGameRecord
                {
                    RommGameId = gameId,
                    Title = game.Title,
                    Platform = game.Platform,
                    Category = game.Genres?.FirstOrDefault(),
                    RemotePath = remotePath,
                    FileName = fileName,
                    InstalledPath = installedPath,
                    Layout = layout.ToString(),
                    InstalledAt = DateTime.UtcNow,
                });
            }

            RommLogger.Log($"[Repair] Game {gameId} '{game.Title}': adopted valid install at '{installedPath}'");
            return true;
        }

        /// <summary>
        /// Clears the LaunchBox Installed/ApplicationPath fields when they point
        /// at content that does not exist. Returns true when changed.
        /// </summary>
        private static bool ClearIfInvalid(IGame game, string expectedPath)
        {
            var appPath = game.ApplicationPath;
            var appPathOk = !string.IsNullOrWhiteSpace(appPath)
                && (File.Exists(appPath) || Directory.Exists(appPath));
            var expectedOk = !string.IsNullOrWhiteSpace(expectedPath)
                && (File.Exists(expectedPath) || Directory.Exists(expectedPath));

            if (appPathOk || expectedOk)
                return false;

            if (game.Installed != true && string.IsNullOrWhiteSpace(appPath))
                return false;

            RommLogger.Log($"[Repair] Game '{game.Title}': clearing stale Installed/ApplicationPath (missing '{appPath}')");
            game.Installed = false;
            game.ApplicationPath = null;
            return true;
        }

        private static string GetField(IGame game, string name)
        {
            try
            {
                return game.GetAllCustomFields()
                    .FirstOrDefault(f => f.Name == name)?.Value;
            }
            catch
            {
                return null;
            }
        }
    }
}
