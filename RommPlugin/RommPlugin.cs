using System;
using System.IO;
using System.Linq;
using RommPlugin.ApiClient;
using RommPlugin.Core;
using RommPlugin.Core.Locale;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;
using RommPlugin.Core.Models.Statics;
using RommPlugin.Core.Services;
using RommPlugin.Core.Storage;
using RommPlugin.Services;
using RommPlugin.UI.Helpers;
using RommPlugin.UI.Prompts;
using Unbroken.LaunchBox.Plugins;
using Unbroken.LaunchBox.Plugins.Data;
using Microsoft.Extensions.DependencyInjection;

namespace RommPlugin
{
    /// <summary>
    /// Main plugin class that handles system events and game launching hooks for the RomM integration.
    /// </summary>
    public class RommMenuPlugin : ISystemEventsPlugin, IGameLaunchingPlugin
    {
        private DateTime? _gameStartTime;
        private IGame _currentGame;
        private int _currentRommId;
        private readonly object _gameLock = new object();

        /// <inheritdoc/>
        public async void OnEventRaised(string eventType)
        {
            try
            {
                var pluginFolder = RommPaths.PluginFolder;

                if (eventType != SystemEventTypes.LaunchBoxStartupCompleted)
                {
                    return;
                }

                var settings = RommPluginStorage.Load();

                RommLogger.Initialize(settings.SaveLogs, settings.LogRetentionDays);

                ServiceLocator.Initialize(services =>
                {
                    var installedGamesPath = System.IO.Path.Combine(RommPaths.PluginFolder, RommPlugin.Core.Constants.RommConstants.InstalledGamesFile);

                    services.AddSingleton<IRommApiClient>(sp =>
                    {
                        var s = RommPluginStorage.Load();
                        return new RommApiClient(s.RommBaseUrl ?? "http://localhost");
                    });
                    services.AddSingleton<IRuntimeSettingsConsumer>(sp =>
                        (IRuntimeSettingsConsumer)sp.GetRequiredService<IRommApiClient>());
                    services.AddSingleton<IDownloadQueueService>(sp =>
                    {
                        var s = RommPluginStorage.Load();
                        var svc = new DownloadQueueService(
                            RommPaths.DownloadStateFile,
                            s.RomsPath ?? "",
                            s.RommBaseUrl ?? "http://localhost",
                            RommPlugin.Core.Constants.RommConstants.MaxConcurrentDownloads);
                        svc.SetAuthentication(s.RommBaseUrl, s.ClientApiToken, s.Username, s.Password);
                        return svc;
                    });
                    services.AddSingleton<IRuntimeSettingsConsumer>(sp =>
                        (IRuntimeSettingsConsumer)sp.GetRequiredService<IDownloadQueueService>());
                    services.AddSingleton<IInstalledGamesService>(sp =>
                        new InstalledGamesService(installedGamesPath));
                    services.AddSingleton<IRommMetadataMapper, RommMetadataMapper>();
                    services.AddSingleton<IRommBackupService, RommBackupService>();
                    services.AddSingleton<IRommHierarchyCli, RommHierarchyCli>();
                    services.AddSingleton<IRommScreenshotSync>(sp =>
                        new RommScreenshotSync(sp.GetRequiredService<IRommApiClient>()));
                    services.AddSingleton<IRommStatsService>(sp =>
                        new RommStatsService(sp.GetRequiredService<IRommApiClient>()));
                    services.AddSingleton<IRommSyncService, RommSyncService>();
                    services.AddSingleton<ILaunchBoxGameGateway, LaunchBoxGameGateway>();
                    services.AddSingleton<IGameFileDeleter, GameFileDeleter>();
                    services.AddSingleton<IGameUninstaller, GameUninstaller>();
                    services.AddSingleton<IRommResetServerService, RommResetServerService>();
                    services.AddSingleton<IRommProcessInstallUninstallService, RommProcessInstallUninstallService>();
                    services.AddSingleton<RommConnectionTester>();
                });

                var localeFolder = RommPaths.LocalesFolder;
                try
                {
                    LocaleManager.Initialize(localeFolder, settings.Language ?? "en");
                }
                catch
                {
                }

                // LaunchBox relaunches itself with "-recovery" after an unclean
                // shutdown. That instance shares the plugin's state files with
                // the primary one, so all mutating startup work (updates, auto
                // sync, pending installs) is left to the primary instance.
                if (LaunchBoxInstance.IsRecoveryInstance())
                {
                    RommLogger.Log("[RommPlugin] LaunchBox recovery instance: read-only (no update, sync or install work)");
                    return;
                }

                SessionSuppressStorage.Delete();

                // Handle the self-update flow before any other startup work.
                // The updater exits LaunchBox, so running it in parallel with
                // the auto sync used to kill the sync midway and hide the
                // update prompt behind the sync progress window. If the user
                // defers the update, startup continues normally (including
                // the auto sync).
                var hadPendingUpdate = GitHubUpdateService.HasPendingUpdate();
                var updateOrchestrator = new PluginUpdateOrchestrator(new WinFormsUpdatePrompts());

                if (updateOrchestrator.HandlePendingOnStartup() == StartupUpdateOutcome.Applying)
                {
                    return;
                }

                if (!hadPendingUpdate && settings.AutoUpdateEnabled)
                {
                    if (await updateOrchestrator.CheckAndPromptOnStartupAsync() == StartupUpdateOutcome.Applying)
                    {
                        return;
                    }
                }

                if (settings.ProcessPendingOnStartup)
                {
                    try
                    {
                        var stateFilePath = RommPaths.DownloadStateFile;

                        var stateRead = DownloadStateIO.Read(stateFilePath);
                        if (!stateRead.Success)
                        {
                            // Unreadable after retries: never treat it as an empty
                            // queue and hide pending startup work.
                            RommLogger.LogError("[RommPlugin] Startup pending check could not read download-state.json: " + stateRead.Error);
                            GameManagerLauncher.EnsureOpen();
                        }
                        else if (!stateRead.Missing)
                        {
                            var hasPending = stateRead.Items.Any(
                                i => i != null &&
                                    (i.Status == DownloadStatus.WaitingInstall ||
                                     i.Status == DownloadStatus.WaitingUninstall));

                            if (hasPending)
                            {
                                RommPlugin.Services.GameManagerLauncher.EnsureOpen();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        RommLogger.LogError("[RommPlugin] Startup pending check error: " + ex);
                    }
                }

                try
                {
                    var installedService = ServiceLocator.GetService<IInstalledGamesService>();
                    var queueService = ServiceLocator.GetService<IDownloadQueueService>();
                    queueService.LoadState();

                    // Automatic, idempotent repair of legacy wrapper archives
                    // (+ XML/installed-games/download-state alignment) before the
                    // LaunchBox flag reconciliation reads the records.
                    try
                    {
                        var repairSummary = InstalledRepairAction.Run();
                        if (repairSummary != null && (repairSummary.Repaired > 0 || repairSummary.Failed > 0))
                        {
                            RommLogger.Log(
                                $"[WrapperRepair] startup auto-repair: inspected={repairSummary.Inspected}, " +
                                $"wrappers={repairSummary.WrappersFound}, repaired={repairSummary.Repaired}, failed={repairSummary.Failed}");
                        }
                    }
                    catch (Exception repairEx)
                    {
                        RommLogger.LogError("[WrapperRepair] startup auto-repair error: " + repairEx);
                        InstallFlagRepairRunner.RepairAll(installedService, queueService);
                    }

                    // Startup cleanup is conservative and runs in the background
                    // so a large ROMs folder cannot delay LaunchBox start-up.
                    var cleanupSettings = RommPluginStorage.Load();
                    if (cleanupSettings != null && cleanupSettings.CleanupOnStartup)
                    {
                        _ = System.Threading.Tasks.Task.Run(() =>
                            RommCleanupCoordinator.RunAutomatic(
                                cleanupSettings,
                                queueService,
                                RommPaths.PluginFolder,
                                RommCleanupTrigger.Startup));
                    }
                }
                catch (Exception ex)
                {
                    RommLogger.LogError("[RommPlugin] Startup repair/cleanup error: " + ex);
                }

                try
                {
                    var lastAutoSync = GetLastAutoSyncAt();

                    if (settings.AutoSyncIntervalDays == -1)
                    {
                        RommLogger.Log("Auto sync disabled (interval = -1)");
                    }
                    else
                    {
                    var hasSelection = settings.LastSelectedPlatformIds != null && settings.LastSelectedPlatformIds.Count > 0;

                    var shouldSync = hasSelection && (
                        settings.AutoSyncIntervalDays == 0
                        || lastAutoSync == null
                        || (DateTime.UtcNow - lastAutoSync.Value).TotalDays >= settings.AutoSyncIntervalDays);

                    if (shouldSync)
                    {
                        if (string.IsNullOrWhiteSpace(settings.RommBaseUrl))
                        {
                            RommLogger.Log("Auto sync skipped: RomM base URL not configured");
                        }
                        else
                        {
                        RommLogger.Log("Auto sync triggered on startup");
                        var autoSyncApi = (RommApiClient)ServiceLocator.GetService<IRommApiClient>();
                        autoSyncApi.ApplyAuthentication(settings);
                        var autoSyncService = ServiceLocator.GetService<IRommSyncService>();
                        autoSyncService.SetApi(autoSyncApi);
                        await autoSyncService.SyncAsync(headless: true);
                        SaveLastAutoSyncAt(DateTime.UtcNow);
                        }
                    }
                    }
                }
                catch (Exception ex)
                {
                    RommLogger.LogError("[RommPlugin] Auto sync error: " + ex);
                }
            }
            catch (Exception ex)
            {
                RommLogger.LogError("[RommPlugin] Unhandled error in OnEventRaised: " + ex);
            }
        }

        /// <inheritdoc/>
        public void OnBeforeGameLaunching(IGame game, IAdditionalApplication app, IEmulator emulator)
        {
            try
            {
                var settings = RommPluginStorage.Load();
                if (!settings.UpdateStatsOnGameLaunch)
                {
                    return;
                }

                if (game == null)
                {
                    return;
                }

                var fields = game.GetAllCustomFields().GroupBy(f => f.Name).ToDictionary(g => g.Key, g => g.Last().Value);
                if (!fields.TryGetValue(GameCustomFields.GameId, out var rommIdStr) || !int.TryParse(rommIdStr, out var rommId))
                {
                    return;
                }

                lock (_gameLock)
                {
                    _gameStartTime = DateTime.UtcNow;
                    _currentGame = game;
                    _currentRommId = rommId;
                }

                RommLogger.Log($"Game starting: {game.Title} (RomM ID: {rommId})");
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"Error in OnBeforeGameLaunching: {ex.Message}");
            }
        }

        /// <inheritdoc/>
        public async void OnAfterGameLaunched(IGame game, IAdditionalApplication app, IEmulator emulator)
        {
            IGame currentGame;
            int currentRommId;

            try
            {
                var settings = RommPluginStorage.Load();
                if (!settings.UpdateStatsOnGameLaunch)
                {
                    return;
                }

                lock (_gameLock)
                {
                    if (_currentGame == null || _currentRommId == 0)
                    {
                        return;
                    }

                    currentGame = _currentGame;
                    currentRommId = _currentRommId;
                }

                if (string.IsNullOrWhiteSpace(settings.RommBaseUrl))
                {
                    return;
                }

                var api = (RommApiClient)ServiceLocator.GetService<IRommApiClient>();
                try
                {
                    api.ApplyAuthentication(settings);

                    var syncService = (RommSyncService)ServiceLocator.GetService<IRommSyncService>();
                    syncService.SetApi(api);

                    await syncService.SyncStatsOnGameLaunch(currentGame, currentRommId);
                    PluginHelper.DataManager.Save();
                    var remoteGame = await api.GetGameByIdAsync(currentRommId);
                    if (remoteGame != null)
                    {
                        await syncService.SyncScreenshotsBidirectional(currentGame, remoteGame, settings);
                    }
                }
                catch (Exception ex)
                {
                    RommLogger.LogError($"Error in OnAfterGameLaunched: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"Error in OnAfterGameLaunched: {ex.Message}");
            }
        }

        /// <inheritdoc/>
        public async void OnGameExited()
        {
            IGame game;
            int rommId;
            DateTime gameStart;

            try
            {
                var settings = RommPluginStorage.Load();
                if (!settings.UpdateStatsOnGameLaunch)
                {
                    return;
                }

                lock (_gameLock)
                {
                    if (_currentGame == null || _currentRommId == 0 || !_gameStartTime.HasValue)
                    {
                        return;
                    }

                    game = _currentGame;
                    rommId = _currentRommId;
                    gameStart = _gameStartTime.Value;
                }

                if (string.IsNullOrWhiteSpace(settings.RommBaseUrl))
                {
                    return;
                }

                var api = (RommApiClient)ServiceLocator.GetService<IRommApiClient>();
                try
                {
                    api.ApplyAuthentication(settings);

                    var syncService = (RommSyncService)ServiceLocator.GetService<IRommSyncService>();
                    syncService.SetApi(api);

                    await syncService.SyncStatsOnGameExit(game, rommId, gameStart);
                    PluginHelper.DataManager.Save();
                    var remoteGame = await api.GetGameByIdAsync(rommId);
                    if (remoteGame != null)
                    {
                        await syncService.SyncScreenshotsBidirectional(game, remoteGame, settings);
                    }
                }
                catch (Exception ex)
                {
                    RommLogger.LogError($"Error in OnGameExited: {ex.Message}");
                }

                RommLogger.Log($"Game exited: {game.Title} (RomM ID: {rommId})");
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"Error in OnGameExited: {ex.Message}");
            }
            finally
            {
                lock (_gameLock)
                {
                    _gameStartTime = null;
                    _currentGame = null;
                    _currentRommId = 0;
                }
            }
        }

        private DateTime? GetLastAutoSyncAt()
        {
            try
            {
                var settings = RommPluginStorage.Load();
                return settings.LastAutoSyncAt;
            }
            catch
            {
            }

            return null;
        }

        private void SaveLastAutoSyncAt(DateTime dateTime)
        {
            try
            {
                var settings = RommPluginStorage.Load();
                settings.LastAutoSyncAt = dateTime;
                RommPluginStorage.Save(settings);
            }
            catch
            {
            }
        }
    }
}
