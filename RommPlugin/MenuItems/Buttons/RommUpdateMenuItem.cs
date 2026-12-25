using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using RommPlugin.ApiClient;
using RommPlugin.Core;
using RommPlugin.Core.Locale;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;
using RommPlugin.Core.Storage;
using RommPlugin.Helpers;
using RommPlugin.Services;
using RommPlugin.UI.Forms;
using RommPlugin.UI.Helpers;
using Unbroken.LaunchBox.Plugins;
using Unbroken.LaunchBox.Plugins.Data;

namespace RommPlugin.MenuItems.Buttons
{
    /// <summary>
    /// Context menu item that synchronizes metadata for a single game between LaunchBox and RomM.
    /// </summary>
    public class RommUpdateMenuItem : RommMenuItem, IGameMenuItemPlugin
    {
        /// <inheritdoc/>
        public override string Caption => LocaleManager.Get("context.update_metadata");

        /// <inheritdoc/>
        public bool SupportsMultipleGames => false;

        /// <inheritdoc/>
        public bool GetIsValidForGame(IGame selectedGame)
        {
            return RommGameHelpers.TryGetRommId(selectedGame, out _);
        }

        /// <inheritdoc/>
        public override void OnSelected()
        {
        }

        /// <inheritdoc/>
        public async void OnSelected(IGame selectedGame)
        {
            try
            {
                if (!RommGameHelpers.TryGetRommId(selectedGame, out var rommId))
                {
                    return;
                }

                var settings = RommPluginStorage.Load();
                if (string.IsNullOrWhiteSpace(settings.RommBaseUrl))
                {
                    using (var form = new ConfirmForm(LocaleManager.Get("error.settings_not_configured")))
                    {
                        form.ShowDialog();
                    }
                    return;
                }

                // Pushing local data requires admin privileges; check it before
                // opening a progress window for a purely informational outcome.
                if (settings.KeepLocalData && !settings.IsAdmin)
                {
                    using (var form = new ConfirmForm(LocaleManager.Get("sync.update_metadata_admin_required")))
                    {
                        form.ShowDialog();
                    }
                    return;
                }

                var client = (RommApiClient)ServiceLocator.GetService<IRommApiClient>();
                client.ApplyAuthentication(settings);

                var syncService = (RommSyncService)ServiceLocator.GetService<IRommSyncService>();
                syncService.SetApi(client);

                var updated = false;
                string failureMessage = null;

                RommLogger.Log($"[RommPlugin] Updating metadata for '{selectedGame.Title}' (RomM id {rommId})");

                await ProgressRunner.RunAsync(
                    LocaleManager.Get("context.update_metadata"),
                    async progress =>
                    {
                        progress.SetStatus(LocaleManager.Get("context.update_metadata_progress", selectedGame.Title));

                        try
                        {
                            progress.CancellationToken.ThrowIfCancellationRequested();

                            var rommGame = await client.GetGameByIdAsync(rommId);

                            if (rommGame == null)
                            {
                                failureMessage = string.Format(
                                    LocaleManager.Get("error.game_not_found"), rommId);
                                return;
                            }

                            if (settings.KeepLocalData)
                            {
                                await syncService.PushGameMetadataAsync(selectedGame, rommGame, settings);
                            }
                            else
                            {
                                syncService.ApplyServerMetadata(selectedGame, rommGame, settings);
                                progress.CancellationToken.ThrowIfCancellationRequested();
                                await syncService.SyncScreenshotsBidirectional(selectedGame, rommGame, settings);
                            }

                            RommGameHelpers.SetCustomField(selectedGame, GameCustomFields.LastSyncedAt, DateTime.UtcNow.ToString("o"));
                            RommGameHelpers.SetCustomField(selectedGame, GameCustomFields.LocalMetadataHash,
                                RommMetadataComparer.ComputeLocalMetadataHash(selectedGame));
                            RommGameHelpers.SetCustomField(selectedGame, GameCustomFields.RemoteMetadataHash,
                                RommMetadataComparer.ComputeRemoteMetadataHash(rommGame));

                            PluginHelper.DataManager.Save();
                            updated = true;
                        }
                        catch (OperationCanceledException)
                        {
                            // The user closed the progress window: leave quietly.
                            throw;
                        }
                        catch (Exception ex)
                        {
                            failureMessage = ex.Message;
                        }
                    });

                if (updated)
                {
                    RommLogger.Log($"[RommPlugin] Metadata updated for '{selectedGame.Title}' (RomM id {rommId})");
                    using (var form = new ConfirmForm(
                        LocaleManager.Get("context.update_metadata_done", selectedGame.Title)))
                    {
                        form.ShowDialog();
                    }
                }
                else if (!string.IsNullOrWhiteSpace(failureMessage))
                {
                    RommLogger.LogError("[RommPlugin] update metadata error: " + failureMessage);
                    using (var form = new ConfirmForm(failureMessage))
                    {
                        form.ShowDialog();
                    }
                }
            }
            catch (Exception ex)
            {
                RommLogger.LogError("[RommPlugin] update metadata error: " + ex);
                using (var form = new ConfirmForm(ex.Message))
                {
                    form.ShowDialog();
                }
            }
        }

        /// <inheritdoc/>
        public bool GetIsValidForGames(IGame[] selectedGames)
        {
            return false;
        }

        /// <inheritdoc/>
        public void OnSelected(IGame[] selectedGames)
        {
        }
    }
}
