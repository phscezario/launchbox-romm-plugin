using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json;
using Formatting = Newtonsoft.Json.Formatting;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;
using RommPlugin.Core.Storage;

namespace RommPlugin.Core.Services
{
    /// <summary>
    /// Summary of a legacy wrapper-archive repair pass over installed records.
    /// </summary>
    public sealed class LegacyWrapperRepairSummary
    {
        /// <summary>File-based installed records whose path was inspected.</summary>
        public int Inspected { get; set; }

        /// <summary>Legacy single-entry wrapper archives found.</summary>
        public int WrappersFound { get; set; }

        /// <summary>Wrappers successfully unwrapped in place.</summary>
        public int Repaired { get; set; }

        /// <summary>Wrappers that could not be repaired safely.</summary>
        public int Failed { get; set; }

        /// <summary>Whether this was a preview-only pass (no changes).</summary>
        public bool DryRun { get; set; }
    }

    /// <summary>
    /// Repairs installed game records whose file is still a legacy bulk-download
    /// wrapper zip (<c>roms/&lt;platform&gt;/&lt;file&gt;</c>).
    ///
    /// The pass is idempotent: already unwrapped files (or real archives with
    /// multiple entries) are skipped. On success the record's
    /// <see cref="InstalledGameRecord.InstalledPath"/> and layout are updated;
    /// when the real file carries a different extension (for example
    /// <c>game.chd.zip</c> becomes <c>game.chd</c>) the LaunchBox-side
    /// ApplicationPath, <c>installed-games.json</c> and <c>download-state.json</c>
    /// are reconciled too. Never overwrites an existing destination file.
    /// </summary>
    public static class LegacyWrapperRepairRunner
    {
        /// <summary>
        /// Runs the repair over all active file records in <paramref name="file"/>.
        /// When <paramref name="pluginFolder"/> is provided the persisted files
        /// (<c>installed-games.json</c>, <c>download-state.json</c> and the
        /// LaunchBox platform XMLs) are updated as well, with timestamped backups.
        /// </summary>
        public static LegacyWrapperRepairSummary RepairAll(
            InstalledGamesFile file,
            bool dryRun,
            Action<string> log = null,
            string pluginFolder = null,
            Action<int, string> onApplicationPathChanged = null,
            IEnumerable<int> gameIds = null)
        {
            var summary = new LegacyWrapperRepairSummary { DryRun = dryRun };

            if (file?.Games == null)
                return summary;

            log = log ?? (_ => { });
            var scope = gameIds == null ? null : new HashSet<int>(gameIds);

            var updatedPaths = new Dictionary<int, string>();
            var xmlPaths = new Dictionary<int, string>();
            var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

            string installedPathFile = null;
            string statePathFile = null;
            string backupDir = null;
            string platformsDir = null;

            if (!string.IsNullOrWhiteSpace(pluginFolder))
            {
                installedPathFile = Path.Combine(pluginFolder, RommConstants.InstalledGamesFile);
                statePathFile = Path.Combine(pluginFolder, RommConstants.DownloadStateFile);
                try
                {
                    var dataDir = Path.GetFullPath(Path.Combine(pluginFolder, "..", "..", "Data"));
                    platformsDir = Path.Combine(dataDir, "Platforms");
                    backupDir = Path.Combine(dataDir, RommConstants.BackupFolderName);
                }
                catch
                {
                }
            }

            foreach (var record in file.Games)
            {
                if (record == null || record.UninstalledAt.HasValue)
                    continue;
                if (scope != null && !scope.Contains(record.RommGameId))
                    continue;

                var installedPath = record.InstalledPath;
                if (string.IsNullOrWhiteSpace(installedPath))
                    continue;

                if (Directory.Exists(installedPath))
                {
                    // Folder install with _launchbox.json is already the real
                    // content ("publish folder without wrapper"); only align the
                    // layout metadata if an older pass recorded it wrong.
                    if (File.Exists(Path.Combine(installedPath, RommConstants.LaunchboxConfigFile)))
                    {
                        var folderLayout = GameLayout.FolderGame.ToString();
                        if (!string.Equals(record.Layout, folderLayout, StringComparison.OrdinalIgnoreCase))
                        {
                            summary.WrappersFound++;
                            if (dryRun)
                            {
                                log($"[dry-run] Game {record.RommGameId} '{record.Title}': would publish folder '{installedPath}' as FolderGame");
                                continue;
                            }

                            record.Layout = folderLayout;
                            updatedPaths[record.RommGameId] = installedPath;
                            var folderAppPath = ResolveFolderApplicationPath(installedPath);
                            xmlPaths[record.RommGameId] = folderAppPath;
                            NotifyApplicationPath(onApplicationPathChanged, record.RommGameId, folderAppPath, log);
                            summary.Repaired++;
                            log($"Game {record.RommGameId} '{record.Title}': folder install with config verified at '{installedPath}'");
                        }
                    }
                    continue;
                }

                if (!File.Exists(installedPath))
                    continue; // missing paths are not our concern

                summary.Inspected++;

                // Bulk bundles are always saved as .zip; ordinary raw ROMs are
                // never opened as archives.
                if (installedPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    // A valid extracted folder next to the zip means the wrapper was
                    // already unpacked by an earlier pass/manual extraction.
                    var siblingFolder = Path.Combine(
                        Path.GetDirectoryName(installedPath) ?? "",
                        Path.GetFileNameWithoutExtension(installedPath));
                    if (Directory.Exists(siblingFolder)
                        && File.Exists(Path.Combine(siblingFolder, RommConstants.LaunchboxConfigFile)))
                    {
                        summary.WrappersFound++;
                        if (dryRun)
                        {
                            log($"[dry-run] Game {record.RommGameId} '{record.Title}': would publish folder '{siblingFolder}' instead of wrapper '{installedPath}'");
                            continue;
                        }

                        record.InstalledPath = siblingFolder;
                        record.Layout = GameLayout.FolderGame.ToString();
                        updatedPaths[record.RommGameId] = siblingFolder;
                        var siblingAppPath = ResolveFolderApplicationPath(siblingFolder);
                        xmlPaths[record.RommGameId] = siblingAppPath;
                        NotifyApplicationPath(onApplicationPathChanged, record.RommGameId, siblingAppPath, log);
                        summary.Repaired++;
                        log($"Game {record.RommGameId} '{record.Title}': published folder '{siblingFolder}' (wrapper '{installedPath}')");
                        if (!RommArchiveHelper.DeleteFileWithRetry(installedPath))
                            log($"Game {record.RommGameId} '{record.Title}': could not delete redundant wrapper '{installedPath}' (will retry next pass)");
                        continue;
                    }

                    var info = WrapperArchiveRepair.Inspect(installedPath, record.FileName);
                    if (info.IsWrapper)
                    {
                        summary.WrappersFound++;

                        if (dryRun)
                        {
                            var target = Path.Combine(
                                Path.GetDirectoryName(installedPath) ?? "",
                                info.InnerFileName);
                            log($"[dry-run] Game {record.RommGameId} '{record.Title}': would unwrap '{installedPath}' -> '{target}'");
                            continue;
                        }

                        WrapperRepairResult result;
                        try
                        {
                            result = WrapperArchiveRepair.Unwrap(installedPath, record.FileName);
                        }
                        catch (IOException ex)
                        {
                            summary.Failed++;
                            log($"Game {record.RommGameId} '{record.Title}': skipped locked file '{installedPath}': {ex.Message}");
                            continue;
                        }

                        if (!result.IsWrapper || !result.Success)
                        {
                            summary.Failed++;
                            log($"Game {record.RommGameId} '{record.Title}': could not unwrap '{installedPath}': {result.Error}");
                            continue;
                        }

                        record.InstalledPath = result.FinalPath;
                        record.Layout = GameLayoutDecider.HasArchiveExtension(result.FinalPath)
                            ? GameLayout.RomArchive.ToString()
                            : GameLayout.RomFile.ToString();
                        updatedPaths[record.RommGameId] = result.FinalPath;
                        xmlPaths[record.RommGameId] = result.FinalPath;
                        NotifyApplicationPath(onApplicationPathChanged, record.RommGameId, result.FinalPath, log);
                        summary.Repaired++;
                        log($"Game {record.RommGameId} '{record.Title}': repaired '{installedPath}' -> '{result.FinalPath}'");
                        continue;
                    }
                }

                // Non-wrapper content: keep the persisted layout in sync with
                // what is actually on disk (older records may lack it or carry a
                // stale FolderGame value for an archive/file).
                var expectedLayout = GameLayoutDecider.HasArchiveExtension(installedPath)
                    ? GameLayout.RomArchive.ToString()
                    : GameLayout.RomFile.ToString();
                if (!string.Equals(record.Layout, expectedLayout, StringComparison.OrdinalIgnoreCase))
                {
                    summary.WrappersFound++;
                    if (dryRun)
                    {
                        log($"[dry-run] Game {record.RommGameId} '{record.Title}': would set layout {expectedLayout} for '{installedPath}'");
                        continue;
                    }

                    record.Layout = expectedLayout;
                    updatedPaths[record.RommGameId] = installedPath;
                    xmlPaths[record.RommGameId] = installedPath;
                    NotifyApplicationPath(onApplicationPathChanged, record.RommGameId, installedPath, log);
                    summary.Repaired++;
                    log($"Game {record.RommGameId} '{record.Title}': layout aligned to {expectedLayout} ('{installedPath}')");
                }
            }

            if (!dryRun && updatedPaths.Count > 0 && !string.IsNullOrWhiteSpace(pluginFolder))
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(platformsDir) && Directory.Exists(platformsDir) && xmlPaths.Count > 0)
                    {
                        var xmlUpdates = new Dictionary<int, PlatformXmlGameUpdate>();
                        foreach (var pair in xmlPaths)
                        {
                            xmlUpdates[pair.Key] = new PlatformXmlGameUpdate
                            {
                                ApplicationPath = pair.Value,
                                UpdateApplicationPath = true,
                            };
                        }
                        PlatformXmlRepair.UpdateGames(platformsDir, backupDir, timestamp, xmlUpdates, log);
                    }
                }
                catch (Exception ex)
                {
                    log($"XML update warning: {ex.Message}");
                    RommLogger.LogError($"[WrapperRepair] XML update failed: {ex.Message}");
                }

                try
                {
                    if (backupDir != null)
                        BackupJson(installedPathFile, backupDir, timestamp);
                    SafeFileWriter.WriteAllText(
                        installedPathFile,
                        JsonConvert.SerializeObject(file, Formatting.Indented));
                    log($"Updated {RommConstants.InstalledGamesFile} with {updatedPaths.Count} repaired record(s).");
                }
                catch (Exception ex)
                {
                    log($"Warning: could not update {RommConstants.InstalledGamesFile}: {ex.Message}");
                    RommLogger.LogError($"[WrapperRepair] Failed to update installed-games.json: {ex.Message}");
                }

                try
                {
                    var layouts = file.Games
                        .Where(g => g != null && updatedPaths.ContainsKey(g.RommGameId))
                        .ToDictionary(g => g.RommGameId, g => g.Layout);
                    UpdateDownloadState(statePathFile, backupDir, timestamp, updatedPaths, layouts, log);
                }
                catch (Exception ex)
                {
                    log($"Warning: could not update {RommConstants.DownloadStateFile}: {ex.Message}");
                    RommLogger.LogError($"[WrapperRepair] Failed to update download-state.json: {ex.Message}");
                }
            }

            return summary;
        }

        private static void NotifyApplicationPath(
            Action<int, string> callback,
            int gameId,
            string applicationPath,
            Action<string> log)
        {
            if (callback == null || string.IsNullOrWhiteSpace(applicationPath))
                return;

            try
            {
                callback(gameId, applicationPath);
            }
            catch (Exception ex)
            {
                // The files and persisted JSON are already repaired; the
                // LaunchBox-side in-memory sync is best effort.
                log($"Warning: could not update in-memory LaunchBox path for game {gameId}: {ex.Message}");
            }
        }

        private static string ResolveFolderApplicationPath(string folder)
        {
            return InstallValidation.ResolveFolderApplicationPath(folder);
        }

        private static void UpdateDownloadState(
            string stateFilePath,
            string backupDir,
            string timestamp,
            IDictionary<int, string> updatedPaths,
            IDictionary<int, string> updatedLayouts,
            Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(stateFilePath) || !File.Exists(stateFilePath))
                return;

            var read = DownloadStateIO.Read(stateFilePath);
            if (!read.Success)
            {
                log($"Warning: {RommConstants.DownloadStateFile} unreadable; state paths left unchanged");
                return;
            }
            if (read.Missing || read.State?.Items == null)
                return;

            var changed = false;
            foreach (var item in read.State.Items)
            {
                if (item == null || !updatedPaths.TryGetValue(item.GameId, out var newPath))
                    continue;
                if (!string.Equals(item.FilePath, newPath, StringComparison.Ordinal))
                {
                    item.FilePath = newPath;
                    changed = true;
                }
                if (updatedLayouts != null
                    && updatedLayouts.TryGetValue(item.GameId, out var newLayout)
                    && !string.IsNullOrWhiteSpace(newLayout)
                    && !string.Equals(item.Layout, newLayout, StringComparison.OrdinalIgnoreCase))
                {
                    item.Layout = newLayout;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(item.InstalledPath)
                    && !string.Equals(item.InstalledPath, newPath, StringComparison.OrdinalIgnoreCase)
                    && !Directory.Exists(item.InstalledPath)
                    && !File.Exists(item.InstalledPath))
                {
                    // Only rewrite InstalledPath when it pointed at a path that no
                    // longer exists (the renamed raw file).
                    item.InstalledPath = newPath;
                    changed = true;
                }
            }

            if (!changed)
                return;

            if (!string.IsNullOrWhiteSpace(backupDir))
                BackupJson(stateFilePath, backupDir, timestamp);

            SafeFileWriter.WriteAllText(stateFilePath, JsonConvert.SerializeObject(read.State, Formatting.Indented));
            log($"Updated {RommConstants.DownloadStateFile} for {updatedPaths.Count} repaired game(s).");
        }

        private static void BackupJson(string filePath, string backupDir, string timestamp)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || string.IsNullOrWhiteSpace(backupDir))
                return;
            try
            {
                Directory.CreateDirectory(backupDir);
                var name = Path.GetFileNameWithoutExtension(filePath) + "_" + timestamp + ".json";
                File.Copy(filePath, Path.Combine(backupDir, name), true);
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[WrapperRepair] Backup warning for '{filePath}': {ex.Message}");
            }
        }
    }
}
