using System;
using System.Collections.Generic;
using System.IO;
using RommPlugin.Core.Models;
using RommPlugin.Core.Storage;
using Xunit;

namespace RommPlugin.Tests.Storage
{
    public class RommPluginStorageTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _settingsFile;

        public RommPluginStorageTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "romm_settings_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _settingsFile = Path.Combine(_dir, "settings.json");
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void SaveToAndLoadFrom_RoundTripsEverySettingIncludingCleanupFlags()
        {
            var savedAt = new DateTime(2027, 1, 1, 12, 34, 56, DateTimeKind.Utc);
            var original = new RommPluginSettings
            {
                RommBaseUrl = "http://192.168.1.50:9000",
                Username = "alice",
                Password = "super-secret-password",
                ClientApiToken = "rmm_secret_token_value",
                RomsPath = @"D:\Roms",
                KeepLocalData = true,
                SaveLogs = true,
                ProcessPendingOnStartup = false,
                Language = "pt-BR",
                ForceFullResync = true,
                ForcePushToServer = true,
                LastAutoSyncAt = savedAt,
                LogRetentionDays = 30,
                PublicScreenshots = false,
                UpdateStatsOnGameLaunch = true,
                IsAdmin = true,
                AutoUpdateEnabled = false,
                AutoSyncIntervalDays = 7,
                SaveBatchSize = 12,
                LastSelectedPlatformIds = new List<int> { 1, 4, 9 },
                CleanupAfterInstall = false,
                CleanupOnStartup = false,
                CleanupAfterSync = false
            };

            RommPluginStorage.SaveTo(_settingsFile, original);

            var loaded = RommPluginStorage.LoadFrom(_settingsFile);

            Assert.Equal(original.RommBaseUrl, loaded.RommBaseUrl);
            Assert.Equal(original.Username, loaded.Username);
            Assert.Equal(original.Password, loaded.Password);
            Assert.Equal(original.ClientApiToken, loaded.ClientApiToken);
            Assert.Equal(original.RomsPath, loaded.RomsPath);
            Assert.Equal(original.KeepLocalData, loaded.KeepLocalData);
            Assert.Equal(original.SaveLogs, loaded.SaveLogs);
            Assert.Equal(original.ProcessPendingOnStartup, loaded.ProcessPendingOnStartup);
            Assert.Equal(original.Language, loaded.Language);
            Assert.Equal(original.ForceFullResync, loaded.ForceFullResync);
            Assert.Equal(original.ForcePushToServer, loaded.ForcePushToServer);
            Assert.Equal(original.LastAutoSyncAt, loaded.LastAutoSyncAt);
            Assert.Equal(original.LogRetentionDays, loaded.LogRetentionDays);
            Assert.Equal(original.PublicScreenshots, loaded.PublicScreenshots);
            Assert.Equal(original.UpdateStatsOnGameLaunch, loaded.UpdateStatsOnGameLaunch);
            Assert.Equal(original.IsAdmin, loaded.IsAdmin);
            Assert.Equal(original.AutoUpdateEnabled, loaded.AutoUpdateEnabled);
            Assert.Equal(original.AutoSyncIntervalDays, loaded.AutoSyncIntervalDays);
            Assert.Equal(original.SaveBatchSize, loaded.SaveBatchSize);
            Assert.Equal(original.LastSelectedPlatformIds, loaded.LastSelectedPlatformIds);
            Assert.False(loaded.CleanupAfterInstall);
            Assert.False(loaded.CleanupOnStartup);
            Assert.False(loaded.CleanupAfterSync);
        }

        [Fact]
        public void SaveTo_EncryptsCredentialsOnDisk()
        {
            RommPluginStorage.SaveTo(_settingsFile, new RommPluginSettings
            {
                Password = "plain-password-value",
                ClientApiToken = "rmm_plain_token_value"
            });

            var raw = File.ReadAllText(_settingsFile);

            Assert.DoesNotContain("plain-password-value", raw);
            Assert.DoesNotContain("rmm_plain_token_value", raw);
        }

        [Fact]
        public void LoadFrom_ReturnsDefaultsWhenFileMissing()
        {
            var loaded = RommPluginStorage.LoadFrom(Path.Combine(_dir, "missing.json"));

            Assert.NotNull(loaded);
            Assert.Equal("en", loaded.Language);
            Assert.True(loaded.CleanupAfterInstall);
        }
    }
}
