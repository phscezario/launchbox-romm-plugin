using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using RommPlugin.Core.Storage;
using Unbroken.LaunchBox.Plugins;
using Unbroken.LaunchBox.Plugins.Data;

namespace RommPlugin.UI.Helpers
{
    /// <summary>
    /// Outcome of a LaunchBox-side installed-flags reconciliation pass.
    /// </summary>
    public sealed class InstallFlagRepairSummary
    {
        /// <summary>Active records whose ApplicationPath/Installed fields were rewritten.</summary>
        public int Repaired { get; set; }

        /// <summary>Installed-games records whose path or layout metadata was rewritten.</summary>
        public int RecordsRepaired { get; set; }

        /// <summary>Queue rows whose stored paths/layout were aligned with the install.</summary>
        public int QueueRepaired { get; set; }

        /// <summary>Games whose files are gone and were queued for download again.</summary>
        public int Requeued { get; set; }

        /// <summary>Stale flags cleared or unregistered valid installs adopted.</summary>
        public int Cleared { get; set; }

        /// <summary>Total LaunchBox-side adjustments (or that a dry-run would make).</summary>
        public int Total => Repaired + RecordsRepaired + QueueRepaired + Requeued + Cleared;
    }

    /// <summary>
    /// Shared installed-flags reconciliation: rewrites LaunchBox-side
    /// ApplicationPath/Installed fields from installed-games records when the
    /// files exist on disk, or re-queues the download when they are gone.
    ///
    /// It also repairs stale records/layouts and queue paths, adopts valid
    /// installs missing an active record (including clearing a previous
    /// uninstalled marker) and clears "falsely installed" flags left by older
    /// versions on games whose resolved path does not exist or is a folder
    /// without <c>_launchbox.json</c>.
    ///
    /// Platform XMLs are updated atomically (with backups) and LaunchBox's
    /// in-memory data is saved so both copies agree. Silent (log only); safe to
    /// call from startup and from the Game Manager.
    /// </summary>
    public static class InstallFlagRepairRunner
    {
        private sealed class ResolvedRecord
        {
            public string Path { get; set; }
            public string Layout { get; set; }
        }

        /// <summary>
        /// Reconciles active installed-games records with the LaunchBox-side fields.
        /// When <paramref name="gameIds"/> is provided only those games are
        /// inspected/repaired. With <paramref name="dryRun"/> the pass only counts
        /// what would be changed and mutates nothing (no saves, no enqueue).
        /// </summary>
        public static InstallFlagRepairSummary RepairAll(
            IInstalledGamesService installedService,
            IDownloadQueueService queueService,
            IEnumerable<int> gameIds = null,
            bool dryRun = false)
        {
            var summary = new InstallFlagRepairSummary();
            if (installedService == null || queueService == null) return summary;

            var settings = RommPluginStorage.Load();
            var scope = gameIds == null ? null : new HashSet<int>(gameIds);
            Func<int, bool> inScope = id => scope == null || scope.Contains(id);

            try
            {
                var allActive = installedService.GetAll()
                    .Where(r => r != null && !r.UninstalledAt.HasValue)
                    .ToList();
                var records = allActive
                    .Where(r => inScope(r.RommGameId))
                    .ToList();

                var activeIds = new HashSet<int>(allActive.Select(r => r.RommGameId));

                var gamesById = new Dictionary<int, IGame>();
                foreach (var game in PluginHelper.DataManager.GetAllGames())
                {
                    if (game == null || game.Platform == null
                        || !game.Platform.StartsWith(RommConstants.PlatformPrefix))
                        continue;

                    var value = game.GetAllCustomFields()
                        .FirstOrDefault(f => f.Name == GameCustomFields.GameId)?.Value;
                    if (int.TryParse(value, out var id) && inScope(id) && !gamesById.ContainsKey(id))
                        gamesById[id] = game;
                }

                var changed = false;
                var queueDirty = false;
                var xmlUpdates = new Dictionary<int, PlatformXmlGameUpdate>();
                var resolvedRecords = new Dictionary<int, ResolvedRecord>();

                foreach (var record in records)
                {
                    if (!gamesById.TryGetValue(record.RommGameId, out var game))
                    {
                        logSkip(record, "not found in LaunchBox");
                        continue;
                    }

                    var layout = InstallValidation.ParseLayout(record.Layout);
                    var installedPath = record.InstalledPath;
                    var actualLayout = InferActualLayout(installedPath);

                    if (!actualLayout.HasValue
                        && TryResolveRecordPath(settings, record, out var resolvedPath, out var resolvedLayout))
                    {
                        installedPath = resolvedPath;
                        actualLayout = resolvedLayout;
                    }

                    if (!actualLayout.HasValue
                        && !string.IsNullOrWhiteSpace(installedPath)
                        && File.Exists(installedPath)
                        && InstallValidation.IsLegacyWrapperArchive(installedPath))
                    {
                        // Wrapper archive is still present (for example a locked
                        // file the wrapper repair pass could not replace): leave
                        // it for that pass instead of re-queueing a download.
                        logSkip(record, "legacy wrapper archive pending repair");
                        continue;
                    }

                    var updatedLayoutName = actualLayout.HasValue
                        ? actualLayout.Value.ToString()
                        : record.Layout;
                    var recordDirty = actualLayout.HasValue
                        && (!string.Equals(record.InstalledPath, installedPath, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(record.Layout, updatedLayoutName, StringComparison.OrdinalIgnoreCase));

                    if (recordDirty)
                    {
                        if (!dryRun)
                        {
                            record.InstalledPath = installedPath;
                            record.Layout = updatedLayoutName;
                            installedService.MarkInstalled(record);
                            RommLogger.Log(
                                $"[Repair] Game {record.RommGameId} '{record.Title}': record aligned to " +
                                $"'{installedPath}' ({updatedLayoutName})");
                        }
                        summary.RecordsRepaired++;
                    }

                    var decisionRecord = dryRun && recordDirty
                        ? CloneRecord(record, installedPath, updatedLayoutName)
                        : record;

                    if (actualLayout.HasValue)
                    {
                        resolvedRecords[record.RommGameId] = new ResolvedRecord
                        {
                            Path = installedPath,
                            Layout = updatedLayoutName,
                        };
                    }

                    var expectedAppPath = actualLayout.HasValue
                        ? ResolveExpectedAppPath(installedPath, actualLayout)
                        : null;

                    var decision = InstallFlagRepairDecider.Decide(
                        decisionRecord,
                        game.ApplicationPath,
                        game.Installed,
                        actualLayout ?? layout,
                        expectedAppPath);

                    if (decision.RepairFields)
                    {
                        if (!dryRun)
                        {
                            if (decision.UpdateApplicationPath)
                                game.ApplicationPath = expectedAppPath ?? installedPath;
                            game.Installed = true;
                            changed = true;
                            MergeXmlUpdate(
                                xmlUpdates,
                                record.RommGameId,
                                expectedAppPath ?? installedPath,
                                decision.UpdateApplicationPath,
                                true);
                            RommLogger.Log(
                                $"[Repair] Game {record.RommGameId} '{record.Title}': LaunchBox flags rewritten " +
                                $"(path='{game.ApplicationPath}')");
                        }
                        summary.Repaired++;
                    }
                    else if (decision.RequeueDownload)
                    {
                        var flagsNeedClear = game.Installed == true
                            || !string.IsNullOrWhiteSpace(game.ApplicationPath);
                        if (flagsNeedClear)
                        {
                            if (!dryRun)
                            {
                                game.Installed = false;
                                game.ApplicationPath = null;
                                changed = true;
                                MergeXmlUpdate(xmlUpdates, record.RommGameId, "", true, false);
                                RommLogger.Log(
                                    $"[Repair] Game {record.RommGameId} '{record.Title}': files missing, cleared stale LaunchBox flags");
                            }
                            summary.Cleared++;
                        }

                        if (string.IsNullOrWhiteSpace(decisionRecord.FileName)
                            || string.IsNullOrWhiteSpace(decisionRecord.RemotePath))
                        {
                            logSkip(record, "files missing and record has no location info");
                            continue;
                        }

                        if (IsTerminalBlocked(queueService, record.RommGameId))
                        {
                            logSkip(record, "files missing but re-download is blocked by a server-side verdict");
                            continue;
                        }

                        if (IsAlreadyQueued(queueService, record.RommGameId))
                        {
                            logSkip(record, "files missing but the game already has a queue row");
                            continue;
                        }

                        if (!dryRun)
                        {
                            queueService.Enqueue(
                                record.RommGameId, record.Title,
                                decisionRecord.FileName, decisionRecord.RemotePath);
                            queueDirty = true;
                            RommLogger.Log(
                                $"[Repair] Game {record.RommGameId} '{record.Title}': files missing, re-queued for download");
                        }
                        summary.Requeued++;
                    }
                }

                // Games without an active record: heal valid installs and clear
                // false "Installed" flags left by older versions. Without this,
                // a broken install kept showing as installed forever.
                foreach (var pair in gamesById)
                {
                    if (activeIds.Contains(pair.Key))
                        continue;

                    if (ReconcileUnregisteredGame(
                        pair.Key, pair.Value, installedService, settings, dryRun, xmlUpdates))
                    {
                        if (!dryRun)
                            changed = true;
                        summary.Cleared++;
                    }
                }

                // Queue rows that still point at a path that no longer exists
                // are aligned with the repaired/valid install for that game.
                RepairQueuePaths(queueService, resolvedRecords, dryRun, ref queueDirty, summary);

                if (!dryRun && xmlUpdates.Count > 0)
                    WritePlatformXmls(xmlUpdates);

                if (!dryRun && changed)
                    PluginHelper.DataManager.Save();

                if (!dryRun && queueDirty)
                {
                    queueService.SaveState();
                    RommLogger.Log($"[Repair] Queue state aligned for {summary.QueueRepaired} item(s)");
                }

                if (!dryRun && summary.Total > 0)
                {
                    RommLogger.Log(
                        $"[Repair] Completed: {summary.Repaired} flag(s) rewritten, " +
                        $"{summary.RecordsRepaired} record(s) aligned, " +
                        $"{summary.QueueRepaired} queue row(s) aligned, " +
                        $"{summary.Requeued} game(s) re-queued, {summary.Cleared} stale/adopted install(s)");
                }
            }
            catch (Exception ex)
            {
                RommLogger.LogException(ex);
            }

            return summary;
        }

        private static bool IsTerminalBlocked(IDownloadQueueService queueService, int gameId)
        {
            if (QueueItems(queueService).Any(i => i != null && i.GameId == gameId && RetryPolicy.IsTerminalBlocked(i)))
                return true;

            // Enqueue also respects a verdict that only lives in the shared
            // state file (another LaunchBox instance may have written it).
            return ReadDiskQueueItems().Any(i => i != null && i.GameId == gameId && RetryPolicy.IsTerminalBlocked(i));
        }

        private static bool IsAlreadyQueued(IDownloadQueueService queueService, int gameId)
        {
            return QueueItems(queueService).Concat(ReadDiskQueueItems()).Any(i =>
                i != null && i.GameId == gameId
                && (i.Status == DownloadStatus.Pending
                    || i.Status == DownloadStatus.Downloading
                    || i.Status == DownloadStatus.WaitingInstall
                    || i.Status == DownloadStatus.Completed
                    || i.Status == DownloadStatus.Cancelled));
        }

        private static IReadOnlyList<DownloadItem> QueueItems(IDownloadQueueService queueService)
        {
            try
            {
                return queueService?.Items ?? Array.Empty<DownloadItem>();
            }
            catch
            {
                return Array.Empty<DownloadItem>();
            }
        }

        private static IReadOnlyList<DownloadItem> ReadDiskQueueItems()
        {
            try
            {
                var read = DownloadStateIO.Read(RommPaths.DownloadStateFile);
                if (!read.Success || read.Missing || read.Items == null)
                    return Array.Empty<DownloadItem>();
                return read.Items;
            }
            catch
            {
                return Array.Empty<DownloadItem>();
            }
        }

        private static void RepairQueuePaths(
            IDownloadQueueService queueService,
            Dictionary<int, ResolvedRecord> resolvedRecords,
            bool dryRun,
            ref bool queueDirty,
            InstallFlagRepairSummary summary)
        {
            if (resolvedRecords.Count == 0 || queueService == null)
                return;

            IReadOnlyList<DownloadItem> items;
            try
            {
                items = queueService.Items ?? Array.Empty<DownloadItem>();
            }
            catch (Exception ex)
            {
                RommLogger.LogError("[Repair] Could not read queue for path alignment: " + ex.Message);
                return;
            }

            foreach (var item in items)
            {
                if (item == null || !resolvedRecords.TryGetValue(item.GameId, out var resolved))
                    continue;

                if (string.IsNullOrWhiteSpace(resolved.Path) || !PathExists(resolved.Path))
                    continue;

                if (RommCleanupCoordinator.IsActiveTransferStatus(item.Status))
                    continue;

                var itemChanged = false;

                if (!string.IsNullOrWhiteSpace(item.FilePath) && !PathExists(item.FilePath))
                {
                    if (!dryRun) item.FilePath = resolved.Path;
                    itemChanged = true;
                }

                if (!string.IsNullOrWhiteSpace(item.InstalledPath) && !PathExists(item.InstalledPath))
                {
                    if (!dryRun) item.InstalledPath = resolved.Path;
                    itemChanged = true;
                }

                if (item.Status == DownloadStatus.Installed)
                {
                    if (string.IsNullOrWhiteSpace(item.FilePath))
                    {
                        if (!dryRun) item.FilePath = resolved.Path;
                        itemChanged = true;
                    }

                    if (string.IsNullOrWhiteSpace(item.InstalledPath))
                    {
                        if (!dryRun) item.InstalledPath = resolved.Path;
                        itemChanged = true;
                    }

                    if (!string.IsNullOrWhiteSpace(resolved.Layout)
                        && !string.Equals(item.Layout, resolved.Layout, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!dryRun) item.Layout = resolved.Layout;
                        itemChanged = true;
                    }
                }

                if (!itemChanged)
                    continue;

                summary.QueueRepaired++;
                if (!dryRun)
                {
                    queueDirty = true;
                    RommLogger.Log(
                        $"[Repair] Game {item.GameId}: queue row path aligned to '{resolved.Path}'");
                }
            }
        }

        private static void WritePlatformXmls(IDictionary<int, PlatformXmlGameUpdate> updates)
        {
            try
            {
                var pluginFolder = RommPaths.PluginFolder;
                var dataDir = Path.GetFullPath(Path.Combine(pluginFolder, "..", "..", "Data"));
                var platformsDir = Path.Combine(dataDir, "Platforms");
                var backupDir = Path.Combine(dataDir, RommConstants.BackupFolderName);
                var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                PlatformXmlRepair.UpdateGames(
                    platformsDir,
                    backupDir,
                    timestamp,
                    updates,
                    message => RommLogger.Log("[Repair] " + message));
            }
            catch (Exception ex)
            {
                RommLogger.LogError("[Repair] Could not update platform XMLs: " + ex.Message);
            }
        }

        private static void MergeXmlUpdate(
            IDictionary<int, PlatformXmlGameUpdate> updates,
            int gameId,
            string applicationPath,
            bool updateApplicationPath,
            bool? installed)
        {
            if (!updates.TryGetValue(gameId, out var update) || update == null)
            {
                update = new PlatformXmlGameUpdate();
                updates[gameId] = update;
            }

            if (updateApplicationPath)
            {
                update.UpdateApplicationPath = true;
                update.ApplicationPath = applicationPath ?? "";
            }

            if (installed.HasValue)
                update.Installed = installed;
        }

        private static InstalledGameRecord CloneRecord(
            InstalledGameRecord record,
            string installedPath,
            string layout)
        {
            return new InstalledGameRecord
            {
                RommGameId = record.RommGameId,
                Title = record.Title,
                Platform = record.Platform,
                Category = record.Category,
                RemotePath = record.RemotePath,
                FileName = record.FileName,
                InstalledPath = installedPath,
                Layout = layout,
                InstalledAt = record.InstalledAt,
                UninstalledAt = record.UninstalledAt,
            };
        }

        private static GameLayout? InferActualLayout(string installedPath)
        {
            if (string.IsNullOrWhiteSpace(installedPath))
                return null;

            try
            {
                if (Directory.Exists(installedPath))
                {
                    return InstallValidation.IsFolderInstallValid(installedPath)
                        ? GameLayout.FolderGame
                        : (GameLayout?)null;
                }

                if (File.Exists(installedPath) && InstallValidation.IsFileInstallValid(installedPath))
                {
                    return GameLayoutDecider.HasArchiveExtension(installedPath)
                        ? GameLayout.RomArchive
                        : GameLayout.RomFile;
                }
            }
            catch
            {
            }

            return null;
        }

        private static string ResolveExpectedAppPath(string installedPath, GameLayout? layout)
        {
            if (string.IsNullOrWhiteSpace(installedPath))
                return null;

            if (layout == GameLayout.FolderGame)
                return InstallValidation.ResolveFolderApplicationPath(installedPath);

            return installedPath;
        }

        private static bool TryResolveRecordPath(
            RommPluginSettings settings,
            InstalledGameRecord record,
            out string resolvedPath,
            out GameLayout resolvedLayout)
        {
            resolvedPath = null;
            resolvedLayout = GameLayout.RomFile;

            if (settings == null
                || string.IsNullOrWhiteSpace(settings.RomsPath)
                || string.IsNullOrWhiteSpace(record.RemotePath)
                || string.IsNullOrWhiteSpace(record.FileName))
            {
                return false;
            }

            var fileName = record.FileName;
            var isFolderGame = !Path.HasExtension(fileName);
            var candidate = InstallValidation.ResolveInstalledPath(
                settings.RomsPath, record.RemotePath, fileName, isFolderGame);

            var candidateLayout = isFolderGame
                ? GameLayout.FolderGame
                : (GameLayoutDecider.HasArchiveExtension(candidate)
                    ? GameLayout.RomArchive
                    : GameLayout.RomFile);

            if (!InstallValidation.IsInstalledPathValid(candidate, candidateLayout))
                return false;

            resolvedPath = candidate;
            resolvedLayout = candidateLayout;
            return true;
        }

        private static bool IsPathValidAnyLayout(string path, out GameLayout layout)
        {
            layout = GameLayout.RomFile;
            if (string.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                if (Directory.Exists(path))
                {
                    if (!InstallValidation.IsFolderInstallValid(path))
                        return false;
                    layout = GameLayout.FolderGame;
                    return true;
                }

                if (!InstallValidation.IsFileInstallValid(path))
                    return false;

                layout = GameLayoutDecider.HasArchiveExtension(path)
                    ? GameLayout.RomArchive
                    : GameLayout.RomFile;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool PathExists(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            try
            {
                return File.Exists(path) || Directory.Exists(path);
            }
            catch
            {
                return false;
            }
        }

        private static bool PathsEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;

            try
            {
                return string.Equals(
                    Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void logSkip(InstalledGameRecord record, string reason)
        {
            RommLogger.Log($"[Repair] Game {record.RommGameId} '{record.Title}': {reason}, skipped");
        }

        /// <summary>
        /// Reconciles a RomM game that has no active installed record. Returns
        /// true when a LaunchBox-side field/record was changed (or would be in a
        /// dry-run).
        /// </summary>
        private static bool ReconcileUnregisteredGame(
            int gameId,
            IGame game,
            IInstalledGamesService installedService,
            RommPluginSettings settings,
            bool dryRun,
            IDictionary<int, PlatformXmlGameUpdate> xmlUpdates)
        {
            var remotePath = GetField(game, GameCustomFields.RemotePath);
            var fileName = GetField(game, GameCustomFields.FileName);
            var fileExtension = GetField(game, GameCustomFields.FileExtension);
            var folderFlag = GetField(game, GameCustomFields.IsFolderGame);

            string desiredPath = null;
            GameLayout? desiredLayout = null;

            if (settings != null
                && !string.IsNullOrWhiteSpace(settings.RomsPath)
                && !string.IsNullOrWhiteSpace(remotePath)
                && !string.IsNullOrWhiteSpace(fileName))
            {
                var isFolderGame = InstallValidation.IsFolderGameEffective(
                    string.Equals(folderFlag, bool.TrueString, StringComparison.OrdinalIgnoreCase),
                    settings.RomsPath,
                    remotePath,
                    fileName,
                    fileExtension);

                var resolved = InstallValidation.ResolveInstalledPath(
                    settings.RomsPath, remotePath, fileName, isFolderGame);
                var resolvedLayout = isFolderGame
                    ? GameLayout.FolderGame
                    : (GameLayoutDecider.HasArchiveExtension(resolved)
                        ? GameLayout.RomArchive
                        : GameLayout.RomFile);

                if (IsPathValidAnyLayout(resolved, out var validLayout)
                    && validLayout == resolvedLayout)
                {
                    desiredPath = resolved;
                    desiredLayout = validLayout;
                }
            }

            if (desiredPath == null
                && IsPathValidAnyLayout(game.ApplicationPath, out var inMemoryLayout))
            {
                desiredPath = game.ApplicationPath;
                desiredLayout = inMemoryLayout;
            }

            if (desiredPath != null)
            {
                if (dryRun)
                    return true;

                var existing = installedService.GetByGameId(gameId);
                var fieldsChanged = false;

                if (!PathsEqual(game.ApplicationPath, desiredPath) || game.Installed != true)
                {
                    game.ApplicationPath = desiredPath;
                    game.Installed = true;
                    fieldsChanged = true;
                    MergeXmlUpdate(xmlUpdates, gameId, desiredPath, true, true);
                }

                installedService.MarkInstalled(new InstalledGameRecord
                {
                    RommGameId = gameId,
                    Title = game.Title,
                    Platform = game.Platform,
                    Category = game.Genres?.FirstOrDefault(),
                    RemotePath = !string.IsNullOrWhiteSpace(remotePath) ? remotePath : existing?.RemotePath,
                    FileName = !string.IsNullOrWhiteSpace(fileName) ? fileName : existing?.FileName,
                    InstalledPath = desiredPath,
                    Layout = desiredLayout.Value.ToString(),
                    InstalledAt = existing != null
                        && !existing.UninstalledAt.HasValue
                        && existing.InstalledAt != default(DateTime)
                        ? existing.InstalledAt
                        : DateTime.UtcNow,
                });

                RommLogger.Log(
                    $"[Repair] Game {gameId} '{game.Title}': adopted valid install at '{desiredPath}'" +
                    (fieldsChanged ? " (LaunchBox flags repaired)" : ""));
                return true;
            }

            // No valid content on disk: clear stale Installed/ApplicationPath
            // fields instead of leaving a phantom install behind. A legacy
            // wrapper archive still waiting for the wrapper repair pass is not
            // phantom content: leave its flags for that pass.
            if (game.Installed != true && string.IsNullOrWhiteSpace(game.ApplicationPath))
                return false;

            if (IsPathValidAnyLayout(game.ApplicationPath, out _))
                return false;

            if (InstallValidation.IsLegacyWrapperArchive(game.ApplicationPath))
                return false;

            if (dryRun)
                return true;

            RommLogger.Log(
                $"[Repair] Game '{game.Title}': clearing stale Installed/ApplicationPath " +
                $"(invalid or missing '{game.ApplicationPath}')");
            game.Installed = false;
            game.ApplicationPath = null;
            MergeXmlUpdate(xmlUpdates, gameId, "", true, false);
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
