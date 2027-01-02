using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Services;
using RommPlugin.Core.Locale;
using RommPlugin.Core.Models;
using RommPlugin.Core.Storage;
using RommPlugin.Helpers;
using RommPlugin.UI.Helpers;
using RommPlugin.UI.Forms;
using Unbroken.LaunchBox.Plugins;
using Unbroken.LaunchBox.Plugins.Data;

namespace RommPlugin.Services
{
    /// <summary>
    /// Processes pending download items (installs and uninstalls) from the RomM server.
    /// Extracts downloaded ROMs, configures LaunchBox games, and handles folder game detection.
    /// </summary>
    public class RommProcessInstallUninstallService : IRommProcessInstallUninstallService
    {
        /// <summary>
        /// How long a trigger waits for a running cross-process pass before
        /// giving up. The wait runs on a pool thread, so it can outlive a long
        /// extraction without freezing the UI. A waiter that gives up is not
        /// lost: the Game Manager retries while the state file still lists
        /// pending installs, and the next pass re-reads that file.
        /// </summary>
        private static readonly TimeSpan InstallLockWait = TimeSpan.FromMinutes(10);

        private bool _lastRunWasCancelled;

        /// <inheritdoc/>
        public bool LastRunWasCancelled
        {
            get { return _lastRunWasCancelled; }
        }

        /// <inheritdoc/>
        public async Task ProcessInstallUninstallEvents(bool showEmptyMessage = true)
        {
            _lastRunWasCancelled = false;

            // LaunchBox spawns a "-recovery" instance after an unclean shutdown.
            // Both instances load the plugin and share the same state files, so
            // mutating work is left to the primary instance only.
            if (LaunchBoxInstance.IsRecoveryInstance())
            {
                RommLogger.Log("[Install] LaunchBox recovery instance: install processing left to the primary instance");
                return;
            }

            // Cross-process single-flight lives here rather than in the caller:
            // the Game Manager closing path, the startup path and a second
            // LaunchBox instance all funnel through this method, and two
            // overlapping runs delete each other's extract folder (which showed
            // up as "installed" rows whose files were gone).
            //
            // Wait instead of skipping: the running pass snapshotted the state
            // file before this trigger's item appeared, so dropping it left the
            // game on "Installing" with the archive intact. The wait runs on a
            // pool thread: this method is called from the Game Manager's UI
            // thread, and blocking it here froze LaunchBox for the whole wait.
            var acquired = await Task.Run(() => InstallProcessLock.TryEnter(InstallLockWait));

            if (!acquired)
                return;

            try
            {
                _lastRunWasCancelled = await ProcessPendingInstallUninstallAsync(showEmptyMessage);
            }
            finally
            {
                InstallProcessLock.Exit();
            }
        }

        private async Task<bool> ProcessPendingInstallUninstallAsync(bool showEmptyMessage)
        {
            var cancelled = false;

            await ProgressRunner.RunAsync(
                LocaleManager.Get("progress.processing"),
                async progress =>
                {
                    var stateFilePath = RommPaths.DownloadStateFile;

                    var stateRead = DownloadStateIO.Read(stateFilePath);
                    if (!stateRead.Success)
                    {
                        // A transient lock/partial read must not be shown as
                        // "no pending installs": that hides pending work.
                        RommLogger.LogError($"[RommPlugin] Failed to read download-state.json: {stateRead.Error}");
                        if (showEmptyMessage)
                        {
                            using (var form = new ConfirmForm(LocaleManager.Get("progress.state_unreadable")))
                            {
                                form.ShowDialog();
                            }
                        }
                        return;
                    }

                    if (stateRead.Missing)
                    {
                        if (showEmptyMessage)
                        {
                            using (var form = new ConfirmForm(LocaleManager.Get("progress.no_pending")))
                            {
                                form.ShowDialog();
                            }
                        }
                        return;
                    }

                    var state = stateRead.State;

                    var waitingItems = state?.Items?
                        .Where(i => i != null && i.Status == DownloadStatus.WaitingInstall)
                        .ToList();

                    if (waitingItems == null || waitingItems.Count == 0)
                    {
                        if (showEmptyMessage)
                        {
                            using (var form = new ConfirmForm(LocaleManager.Get("progress.no_pending")))
                            {
                                form.ShowDialog();
                            }
                        }
                        return;
                    }

                    var settings = RommPluginStorage.Load();
                    var dataManager = PluginHelper.DataManager;

                    var rommGamesOnly = dataManager.GetAllGames()
                        .Where(g => g.Platform != null && g.Platform.StartsWith(RommConstants.PlatformPrefix))
                        .ToList();

                    var gamesById = new Dictionary<int, IGame>();

                    foreach (var game in rommGamesOnly)
                    {
                        if (RommGameHelpers.TryGetRommId(game, out var id))
                        {
                            gamesById[id] = game;
                        }
                    }

                    var totalItems = waitingItems.Count;
                    var completedItems = 0;
                    // Items whose status this batch may overwrite on save. Any
                    // pending item still WaitingInstall at the end was not
                    // touched (cancelled batch) and must not be rewritten.
                    var pendingIds = new HashSet<int>(waitingItems.Select(i => i.GameId));

                    foreach (var item in waitingItems)
                    {
                        // The user may close the progress window between items:
                        // stop cleanly instead of holding the close vetoed for
                        // the whole remaining batch, and fall through to the
                        // state save below so the items already processed are
                        // persisted. Throwing here would skip that save and
                        // replay them as WaitingInstall with their archive
                        // already consumed (a permanent failure). Unprocessed
                        // items stay WaitingInstall and are picked up next run.
                        if (progress.CancellationToken.IsCancellationRequested)
                        {
                            cancelled = true;
                            break;
                        }

                        progress.SetStatus($"Processing: {completedItems} of {totalItems}");

                        string attemptZipPath = null;
                        string attemptExtractDir = null;
                        bool attemptExtractExisted = false;
                        bool attemptPublishedExtractDir = false;
                        IGame game = null;

                        try
                        {
                            if (!gamesById.TryGetValue(item.GameId, out game))
                            {
                                SetStatus(item, DownloadStatus.Failed);
                                item.Error = "Game not found in LaunchBox";
                                completedItems++;
                                continue;
                            }

                            var fields = game.GetAllCustomFields().GroupBy(f => f.Name).ToDictionary(g => g.Key, g => g.Last().Value);

                            fields.TryGetValue(GameCustomFields.RemotePath, out var remotePath);
                            fields.TryGetValue(GameCustomFields.FileName, out var fileName);
                            fields.TryGetValue(GameCustomFields.FileExtension, out var fileExtension);
                            fields.TryGetValue(GameCustomFields.IsFolderGame, out var folderFlagValue);

                            if (string.IsNullOrWhiteSpace(remotePath) || string.IsNullOrWhiteSpace(fileName))
                            {
                                RommLogger.LogError($"[RommPlugin] Game {game.Title} (ID: {item.GameId}) is missing RemotePath or FileName custom fields, skipping");
                                SetStatus(item, DownloadStatus.Failed);
                                item.Error = "Missing custom fields";
                                item.ErrorCode = "MissingCustomFields";
                                completedItems++;
                                continue;
                            }

                            var localFile = Path.Combine(
                                settings.RomsPath,
                                RommConstants.RomsSubfolder,
                                remotePath.Replace("/", "\\"),
                                fileName
                            );

                            // The download may have been moved to <name>.zip (server
                            // streamed a zip) or kept as the original file.
                            var downloadPath = ResolveDownloadedFile(localFile, item.FilePath);

                            // Canonical extraction folder (independent of the .zip
                            // suffix), also used to detect an already-consumed archive.
                            var extractDir = Path.Combine(
                                Path.GetDirectoryName(localFile),
                                Path.GetFileNameWithoutExtension(fileName)
                            );

                            var folderFlag = string.Equals(folderFlagValue, bool.TrueString, StringComparison.OrdinalIgnoreCase);
                            var serverFolderGame = GameLayoutDecider.IsServerFolderGame(fileName, fileExtension)
                                || (string.IsNullOrWhiteSpace(fileExtension) && folderFlag && !Path.HasExtension(fileName));

                            if (downloadPath == null)
                            {
                                // An earlier pass may have extracted the archive and
                                // never committed the status. Complete it instead of
                                // asking the user to delete a valid folder.
                                if (InstallValidation.IsFolderInstallValid(extractDir))
                                {
                                    RommLogger.Log($"[Install] Game {item.GameId} '{item.GameName}': archive already consumed, folder is complete at '{extractDir}'; completing the install");

                                    var completeJsonPath = Path.Combine(extractDir, RommConstants.LaunchboxConfigFile);
                                    ConfigureLaunchBoxGame(game, extractDir, completeJsonPath);
                                    game.Installed = true;

                                    item.Layout = GameLayout.FolderGame.ToString();
                                    item.InstalledPath = extractDir;
                                    item.Error = null;
                                    item.ErrorCode = null;
                                    item.NextRetryAt = null;
                                    SetStatus(item, DownloadStatus.Installed);
                                    item.CompletedAt = DateTime.UtcNow;
                                    CleanupAfterSuccessfulInstall(settings, item, extractDir);
                                    completedItems++;
                                    continue;
                                }

                                RommLogger.LogError($"[Install] Game {item.GameId} '{item.GameName}': ROM file not found at '{localFile}' (incomplete download?)");
                                SetStatus(item, DownloadStatus.Failed);
                                item.Error = "ROM file not found";
                                item.ErrorCode = "FileNotFound";
                                completedItems++;
                                continue;
                            }

                            // Legacy bulk downloads wrapped every game in a
                            // single-entry zip (<c>roms/&lt;platform&gt;/&lt;file&gt;</c>).
                            // Normalize such leftovers through the central helper
                            // before probing/layout so the game points at the real
                            // ROM/archive instead of the wrapper.
                            if (downloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            {
                                var wrapperRepair = ArchiveTool.NormalizeLegacyWrapper(downloadPath, fileName);
                                if (wrapperRepair.IsWrapper)
                                {
                                    if (!wrapperRepair.Success)
                                    {
                                        RommLogger.LogError($"[Install] Game {item.GameId} '{item.GameName}': legacy wrapper archive '{downloadPath}' could not be unwrapped: {wrapperRepair.Error}");
                                        SetStatus(item, DownloadStatus.Failed);
                                        item.Error = "Wrapper archive could not be unwrapped";
                                        item.ErrorCode = "WrapperUnwrapFailed";
                                        item.InstalledPath = null;
                                        item.NextRetryAt = null;
                                        completedItems++;
                                        continue;
                                    }

                                    RommLogger.Log($"[Install] Game {item.GameId} '{item.GameName}': unwrapped legacy wrapper archive '{downloadPath}' -> '{wrapperRepair.FinalPath}'");
                                    downloadPath = wrapperRepair.FinalPath;
                                    // Keep the persisted item aligned with the real
                                    // file (e.g. game.chd.zip -> game.chd).
                                    item.FilePath = downloadPath;
                                }
                            }

                            attemptZipPath = downloadPath;
                            attemptExtractDir = extractDir;
                            attemptExtractExisted = Directory.Exists(extractDir);

                            // Content decides what to do. Only archives carrying
                            // _launchbox.json are unpacked/configured; everything
                            // else is kept exactly as downloaded (never flattened).
                            var probe = ArchiveTool.Probe(downloadPath);

                            // Fail fast on an incomplete server archive: validate
                            // the archived config and its DefaultFileName against
                            // the entry list without extracting gigabytes.
                            ArchiveTool.ValidateLaunchboxConfig(downloadPath, probe);

                            var isZip = downloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || probe.IsArchive;

                            var layout = GameLayoutDecider.Decide(
                                isZip,
                                probe.HasLaunchboxConfig,
                                serverFolderGame,
                                fileName);

                            RommLogger.Log($"[Install] Game {item.GameId} '{item.GameName}': layout={layout} zip={isZip} config={probe.HasLaunchboxConfig} entries={probe.EntryCount} path='{downloadPath}'");

                            if (layout == GameLayout.NeedsConfig)
                            {
                                RommLogger.LogError($"[Install] Game {item.GameId} '{item.GameName}': server folder game has no {RommConstants.LaunchboxConfigFile}; add it on the server and retry");
                                SetStatus(item, DownloadStatus.Failed);
                                item.Error = RommConstants.NeedsConfigMarker;
                                item.ErrorCode = RommConstants.NeedsConfigMarker;
                                item.Layout = GameLayout.NeedsConfig.ToString();
                                item.InstalledPath = null;
                                completedItems++;
                                continue;
                            }

                            var installedPath = downloadPath;

                            if (layout == GameLayout.FolderGame)
                            {
                                if (!ArchiveTool.TryExtractGameFolder(downloadPath, extractDir, out var extractError))
                                {
                                    if (ArchiveTool.LooksLikeCorruption(extractError))
                                    {
                                        throw new ArchiveCorruptException($"extraction failed: {extractError}");
                                    }

                                    // The probe already saw _launchbox.json in the
                                    // archive, so a failed extraction is a local
                                    // transient failure (7-Zip fatal error, disk
                                    // issue, partial write), never proof that the
                                    // server archive lacks the config. Keep the
                                    // downloaded archive for retry.
                                    throw new ArchiveTransientException(
                                        $"extraction failed: {extractError}",
                                        "ArchiveExtractFailed");
                                }

                                // Only set once the staging→destination move
                                // succeeded: from here on the folder is ours.
                                attemptPublishedExtractDir = true;

                                var jsonPath = Path.Combine(extractDir, RommConstants.LaunchboxConfigFile);
                                if (!File.Exists(jsonPath))
                                {
                                    throw new ArchiveTransientException(
                                        $"{RommConstants.LaunchboxConfigFile} missing after extraction",
                                        "ArchiveExtractFailed");
                                }

                                ConfigureLaunchBoxGame(game, extractDir, jsonPath);

                                if (!IsApplicationPathValid(game.ApplicationPath))
                                {
                                    throw new ArchiveIncompleteException(
                                        $"{RommConstants.LaunchboxConfigFile} points to a missing executable: '{game.ApplicationPath}'");
                                }

                                installedPath = extractDir;
                                game.Installed = InstallValidation.IsFolderInstallValid(installedPath);

                                if (!RommArchiveHelper.DeleteFileWithRetry(downloadPath))
                                {
                                    RommLogger.LogError($"[Install] Extracted '{extractDir}' but could not delete source archive '{downloadPath}' (locked?). Delete it manually when possible.");
                                }
                            }
                            else
                            {
                                // No _launchbox.json: keep the downloaded bytes
                                // exactly as they are (zip or ROM file). This is
                                // the rule that prevents flattening arcade/PS1
                                // archives and producing false installs.
                                game.ApplicationPath = downloadPath;
                                installedPath = downloadPath;
                                game.Installed = InstallValidation.IsFileInstallValid(installedPath);
                            }

                            if (game.Installed != true)
                            {
                                throw new ArchiveIncompleteException(
                                    $"installed path is not valid after install: '{installedPath}'");
                            }

                            item.Layout = layout.ToString();
                            item.InstalledPath = installedPath;
                            // The persisted queue row must point at the final
                            // file/folder, not at a legacy wrapper or extracted
                            // archive that no longer exists.
                            item.FilePath = installedPath;
                            item.Error = null;
                            item.ErrorCode = null;
                            item.NextRetryAt = null;
                            SetStatus(item, DownloadStatus.Installed);
                            item.CompletedAt = DateTime.UtcNow;
                            CleanupAfterSuccessfulInstall(settings, item, installedPath);
                            completedItems++;
                        }
                        catch (Exception ex)
                        {
                            var context = $"[Install] Game {item.GameId} '{item.GameName}' zip='{attemptZipPath ?? "(unknown)"}'";
                            // Deliberately NOT clearing game.Installed here. A
                            // failed attempt says nothing about what is already
                            // on disk: flagging it as uninstalled is how a valid
                            // install used to vanish. The installed-games record
                            // (and its repair pass) owns that flag.
                            if (ex is ArchiveIncompleteException)
                            {
                                RommLogger.LogError($"{context} server archive is incomplete/invalid: {ex.Message}. Not re-downloading automatically.");
                                RommOrphanCleanupService.CleanInstallAttempt(
                                    settings.RomsPath,
                                    item.GameId,
                                    item.GameName,
                                    null,
                                    attemptExtractDir,
                                    InstallFailureCleanup.ShouldDeleteExtractDir(attemptExtractExisted, attemptPublishedExtractDir),
                                    null,
                                    // The bytes are unusable; keep them would waste
                                    // gigabytes. A manual Retry downloads again.
                                    attemptZipPath,
                                    true);
                                SetStatus(item, DownloadStatus.Failed);
                                var incomplete = ex as ArchiveIncompleteException;
                                item.Error = incomplete != null && !string.IsNullOrWhiteSpace(incomplete.MissingExecutable)
                                    ? string.Format(LocaleManager.Get("install.missing_executable"), incomplete.MissingExecutable)
                                    : (string.IsNullOrWhiteSpace(ex.Message)
                                        ? RommConstants.ArchiveIncompleteMarker
                                        : ex.Message);
                                item.ErrorCode = RommConstants.ArchiveIncompleteMarker;
                                item.NextRetryAt = null;
                                item.InstalledPath = null;
                            }
                            else if (ex is ArchiveCorruptException)
                            {
                                RommLogger.LogError($"{context} archive is corrupt: {ex.Message}. Deleting it and downloading again.");
                                RommOrphanCleanupService.CleanInstallAttempt(
                                    settings.RomsPath,
                                    item.GameId,
                                    item.GameName,
                                    null,
                                    attemptExtractDir,
                                    InstallFailureCleanup.ShouldDeleteExtractDir(attemptExtractExisted, attemptPublishedExtractDir),
                                    item.PartFilePath,
                                    attemptZipPath,
                                    true);
                                SetStatus(item, DownloadStatus.Failed);
                                item.Error = ex.Message;
                                item.ErrorCode = RommConstants.CorruptArchiveRedownloadCode;
                                item.NextRetryAt = null;
                                item.InstalledPath = null;
                            }
                            else if (ex is InvalidDataException)
                            {
                                RommLogger.LogError($"{context} archive is unreadable (corrupt/truncated): {ex.Message}");
                                RommOrphanCleanupService.CleanInstallAttempt(
                                    settings.RomsPath,
                                    item.GameId,
                                    item.GameName,
                                    null,
                                    attemptExtractDir,
                                    InstallFailureCleanup.ShouldDeleteExtractDir(attemptExtractExisted, attemptPublishedExtractDir),
                                    item.PartFilePath,
                                    attemptZipPath,
                                    true);
                                SetStatus(item, DownloadStatus.Failed);
                                item.Error = RommConstants.CorruptArchiveMarker;
                                item.ErrorCode = RommConstants.CorruptArchiveMarker;
                                item.InstalledPath = null;
                            }
                            else if (ex is ArchiveTransientException)
                            {
                                var transient = (ArchiveTransientException)ex;
                                RommLogger.LogError(
                                    $"{context} transient archive failure (errorCode={transient.ErrorCode}): {ex.Message}. Keeping archive for retry.");
                                RommOrphanCleanupService.CleanInstallAttempt(
                                    settings.RomsPath,
                                    item.GameId,
                                    item.GameName,
                                    null,
                                    attemptExtractDir,
                                    InstallFailureCleanup.ShouldDeleteExtractDir(attemptExtractExisted, attemptPublishedExtractDir),
                                    null,
                                    // Never drop the downloaded archive here: it
                                    // is not proven defective, so a manual Retry
                                    // can reprocess the same bytes after a
                                    // transient read/extraction failure.
                                    attemptZipPath,
                                    false);
                                SetStatus(item, DownloadStatus.Failed);
                                item.Error = ex.Message;
                                item.ErrorCode = transient.ErrorCode;
                                item.NextRetryAt = null;
                                item.InstalledPath = null;
                            }
                            else
                            {
                                RommLogger.LogError($"{context} failed: {ex}");
                                RommOrphanCleanupService.CleanInstallAttempt(
                                    settings.RomsPath,
                                    item.GameId,
                                    item.GameName,
                                    null,
                                    attemptExtractDir,
                                    InstallFailureCleanup.ShouldDeleteExtractDir(attemptExtractExisted, attemptPublishedExtractDir),
                                    // Keep the .part so the retry resumes instead of
                                    // restarting large downloads from zero. Only corrupt
                                    // archives (above) drop it for a clean redownload.
                                    null,
                                    attemptZipPath,
                                    false);
                                SetStatus(item, DownloadStatus.Failed);
                                item.Error = ex.Message;
                                item.ErrorCode = "InstallFailed";
                                item.InstalledPath = null;
                            }
                        }
                    }

                    // The user may cancel while the last item is finishing; the
                    // loop-top check misses it and the caller would reopen the
                    // progress window it just closed.
                    cancelled = cancelled || progress.CancellationToken.IsCancellationRequested;

                    // Save only what this batch settled, merged into a fresh
                    // snapshot: the download queue may have added or progressed
                    // items while the extraction ran, and writing this batch's
                    // stale snapshot would roll them back (or erase a verdict
                    // another instance already committed).
                    var touched = new Dictionary<int, DownloadItem>();
                    foreach (var item in state.Items ?? new List<DownloadItem>())
                    {
                        if (item == null || !pendingIds.Contains(item.GameId)) continue;
                        if (item.Status == DownloadStatus.WaitingInstall) continue;

                        touched[item.GameId] = item;
                    }

                    if (touched.Count > 0)
                    {
                        try
                        {
                            var onDisk = ReadStateItems(stateFilePath);
                            if (onDisk == null)
                            {
                                // Unreadable (not "empty": an empty list means the
                                // user cleared the queue, which must be respected).
                                // Fall back to this batch's own snapshot rather
                                // than writing an empty queue that loses verdicts.
                                onDisk = state.Items ?? new List<DownloadItem>();
                            }

                            var merged = DownloadStateMerger.MergeForInstallSave(touched, onDisk);
                            var mergedState = new DownloadState
                            {
                                Items = merged,
                                LastUpdated = DateTime.UtcNow
                            };

                            var json = JsonConvert.SerializeObject(mergedState, Formatting.Indented);
                            SafeFileWriter.WriteAllText(stateFilePath, json);
                        }
                        catch (Exception ex)
                        {
                            RommLogger.LogError($"[RommPlugin] Failed to save download-state.json: {ex.Message}");
                        }
                    }

                    dataManager.Save();

                    if (cancelled)
                    {
                        RommLogger.Log("[Install] Cancelled by the user; kept the status of the items processed so far");
                    }
                    else
                    {
                        RommLogger.Log("Pending installs processed successfully");

                        if (showEmptyMessage)
                        {
                            using (var form = new ConfirmForm(LocaleManager.Get("progress.finished")))
                            {
                                form.ShowDialog();
                            }
                        }
                    }
                }
            );

            return cancelled;
        }

        /// <summary>
        /// Changes the item status and stamps it: the state file is shared, so
        /// the stamp lets the other process tell this verdict apart from an
        /// older one instead of reapplying a stale status.
        /// </summary>
        /// <summary>
        /// Removes leftovers scoped to a game that just installed successfully:
        /// its .part file and stale staging dirs next to the installed path.
        /// Never touches the installed file/folder itself.
        /// </summary>
        private static void CleanupAfterSuccessfulInstall(
            RommPluginSettings settings,
            DownloadItem item,
            string installedPath)
        {
            if (settings == null || !settings.CleanupAfterInstall || item == null)
                return;

            try
            {
                var cleaned = RommOrphanCleanupService.CleanAfterInstall(
                    settings.RomsPath,
                    item.GameId,
                    item.GameName,
                    installedPath,
                    item.PartFilePath);

                if (cleaned.TotalRemoved > 0)
                {
                    RommLogger.Log(
                        $"[Cleanup] trigger=AfterInstall Game {item.GameId} '{item.GameName}': " +
                        $"removed {cleaned.TotalRemoved} leftover(s)");
                }
            }
            catch (Exception ex)
            {
                RommLogger.LogError(
                    $"[Cleanup] trigger=AfterInstall Game {item.GameId}: {ex.Message}");
            }
        }

        private static void SetStatus(DownloadItem item, DownloadStatus status)
        {
            item.Status = status;
            item.StatusUpdatedAt = DateTime.UtcNow;
        }

        /// <summary>
        /// Fresh read of the shared state file. Returns <c>null</c> when the
        /// file exists but cannot be parsed, so callers can fall back instead of
        /// writing an empty queue over it. A valid file with no items is an
        /// empty list, not a failure: the user cleared the queue.
        /// </summary>
        private static List<DownloadItem> ReadStateItems(string stateFilePath)
        {
            var read = DownloadStateIO.Read(stateFilePath);
            if (!read.Success) return null;
            if (read.Missing) return new List<DownloadItem>();
            return read.Items;
        }

        private void ConfigureLaunchBoxGame(IGame game, string baseFolder, string jsonPath)
        {
            var config = JsonConvert.DeserializeObject<LaunchBoxFolderGameConfig>(File.ReadAllText(jsonPath));

            if (config == null)
            {
                RommLogger.LogError($"[RommPlugin] Failed to deserialize LaunchBox config from {jsonPath}");
                return;
            }

            RommGameHelpers.ClearGameAdditionalApplications(game, baseFolder);

            if (!string.IsNullOrWhiteSpace(config.DefaultFileName))
            {
                game.ApplicationPath = Path.GetFullPath(Path.Combine(baseFolder, config.DefaultFileName));
            }
            else
            {
                // Empty DefaultFileName: the folder itself is the game reference
                // (e.g. PS3 disc folders booted in place by an emulator wrapper).
                game.ApplicationPath = Path.GetFullPath(baseFolder);
            }

            var initialApps = game.GetAllAdditionalApplications().ToList();

            var existingPaths = new HashSet<string>(
                initialApps
                    .Where(a => !string.IsNullOrEmpty(a.ApplicationPath))
                    .Select(a => a.ApplicationPath),
                StringComparer.OrdinalIgnoreCase);

            if (config.AdditionalApplications != null)
            {
                var route = DlcEntryRouting.Decide(config.DlcUseEmulator, game.EmulatorId);
                var initialByPath = initialApps
                    .Where(a => !string.IsNullOrEmpty(a.ApplicationPath))
                    .GroupBy(a => a.ApplicationPath, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                foreach (var app in config.AdditionalApplications)
                {
                    var resolvedPath = RommGameHelpers.ResolvePath(baseFolder, app.Path, false);
                    if (existingPaths.Contains(resolvedPath))
                    {
                        // Align pre-existing entries THAT THIS PLUGIN created
                        // (name carries the platform prefix) to the routed form.
                        // Entries added by the user or another tool are never
                        // touched, nor are pre/post loaders sharing a path.
                        if (route.UseEmulator
                            && initialByPath.TryGetValue(resolvedPath, out var current)
                            && IsPluginOwnedEntry(current.Name)
                            && current.AutoRunBefore != true
                            && current.AutoRunAfter != true)
                        {
                            current.UseEmulator = true;
                            current.EmulatorId = route.EmulatorId;
                            current.WaitForExit = true;
                        }
                        continue;
                    }

                    var add = game.AddNewAdditionalApplication();
                    add.Name = $"{RommConstants.PlatformPrefix}{app.Name}";
                    add.ApplicationPath = resolvedPath;
                    add.CommandLine = app.CommandLine;
                    if (route.UseEmulator)
                    {
                        add.UseEmulator = true;
                        add.EmulatorId = route.EmulatorId;
                        add.WaitForExit = true;
                    }
                    existingPaths.Add(resolvedPath);
                }
            }

            if (config.PreLoaders != null)
            {
                foreach (var loader in config.PreLoaders)
                {
                    var resolvedPath = RommGameHelpers.ResolvePath(baseFolder, loader.Path, loader.FromLaunchBoxRoot ?? false);
                    if (existingPaths.Contains(resolvedPath)) continue;

                    var add = game.AddNewAdditionalApplication();
                    add.Name = $"{RommConstants.PlatformPrefix}{loader.Name}";
                    add.ApplicationPath = resolvedPath;
                    add.CommandLine = loader.CommandLine;
                    add.AutoRunBefore = true;
                    add.WaitForExit = loader.WaitForExit ?? false;
                    existingPaths.Add(resolvedPath);
                }
            }

            if (config.PosLoaders != null)
            {
                foreach (var loader in config.PosLoaders)
                {
                    var resolvedPath = RommGameHelpers.ResolvePath(baseFolder, loader.Path, loader.FromLaunchBoxRoot ?? false);
                    if (existingPaths.Contains(resolvedPath)) continue;

                    var add = game.AddNewAdditionalApplication();
                    add.Name = $"{RommConstants.PlatformPrefix}{loader.Name}";
                    add.ApplicationPath = resolvedPath;
                    add.CommandLine = loader.CommandLine;
                    add.AutoRunAfter = true;
                    existingPaths.Add(resolvedPath);
                }
            }

            if (config.HasDLC == true)
            {
                var dlcFolder = Path.Combine(baseFolder, "_DLCs");

                if (Directory.Exists(dlcFolder))
                {
                    var files = Directory.GetFiles(dlcFolder);
                    var route = DlcEntryRouting.Decide(config.DlcUseEmulator, game.EmulatorId);

                    int index = 1;
                    foreach (var file in files)
                    {
                        if (existingPaths.Contains(file)) continue;

                        var add = game.AddNewAdditionalApplication();
                        add.Name = $"{RommConstants.PlatformPrefix}DLC {index}";
                        add.ApplicationPath = file;
                        if (route.UseEmulator)
                        {
                            add.UseEmulator = true;
                            add.EmulatorId = route.EmulatorId;
                            add.WaitForExit = true;
                        }
                        existingPaths.Add(file);
                        index++;
                    }

                    // Align pre-existing _DLCs entries created by this plugin
                    // (name carries the platform prefix) to the routed form.
                    if (route.UseEmulator)
                    {
                        string dlcRoot = Path.GetFullPath(dlcFolder) + Path.DirectorySeparatorChar;
                        foreach (var current in initialApps)
                        {
                            if (string.IsNullOrEmpty(current.ApplicationPath)) continue;
                            if (!current.ApplicationPath.StartsWith(dlcRoot, StringComparison.OrdinalIgnoreCase)) continue;
                            if (!IsPluginOwnedEntry(current.Name)) continue;
                            if (current.AutoRunBefore == true || current.AutoRunAfter == true) continue;
                            current.UseEmulator = true;
                            current.EmulatorId = route.EmulatorId;
                            current.WaitForExit = true;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Resolves the file the download actually produced. RomM may stream a
        /// zip even when the game name has no extension, so the downloader moves
        /// it to <c>&lt;name&gt;.zip</c>; the reverse is tolerated for older rows.
        /// </summary>
        private static string ResolveDownloadedFile(string localFile, string trackedFilePath = null)
        {
            if (!string.IsNullOrWhiteSpace(trackedFilePath) && File.Exists(trackedFilePath))
                return trackedFilePath;

            if (string.IsNullOrWhiteSpace(localFile))
                return null;

            if (File.Exists(localFile))
                return localFile;

            var withZip = localFile + ".zip";
            if (File.Exists(withZip))
                return withZip;

            if (localFile.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var withoutZip = localFile.Substring(0, localFile.Length - 4);
                if (File.Exists(withoutZip))
                    return withoutZip;
            }

            return null;
        }

        /// <summary>
        /// True when the configured application path exists on disk. Used to
        /// reject an install whose <c>_launchbox.json</c> points at a missing
        /// executable instead of flagging the game as installed.
        /// </summary>
        private static bool IsApplicationPathValid(string path)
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

        /// <summary>
        /// True when an additional application was created by this plugin, which
        /// always prefixes its entries. Keeps DLC routing from mutating entries
        /// the user (or another tool) added to the same game.
        /// </summary>
        private static bool IsPluginOwnedEntry(string name)
        {
            return !string.IsNullOrEmpty(name)
                && name.StartsWith(RommConstants.PlatformPrefix, StringComparison.Ordinal);
        }

    }
}
