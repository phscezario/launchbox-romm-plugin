using System;
using System.Collections.Generic;
using System.IO;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class RommCleanupCoordinatorTests : IDisposable
    {
        private readonly string _root;
        private readonly string _plugin;

        public RommCleanupCoordinatorTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "cleanupcoord_" + Guid.NewGuid().ToString("N"));
            _plugin = Path.Combine(_root, "plugin");
            Directory.CreateDirectory(_root);
            Directory.CreateDirectory(_plugin);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        private static RommPluginSettings Settings(string romsRoot) => new RommPluginSettings
        {
            RomsPath = romsRoot,
            CleanupAfterInstall = true,
            CleanupOnStartup = true,
            CleanupAfterSync = true,
        };

        private static void TouchStale(string path, TimeSpan age)
        {
            if (Directory.Exists(path))
                Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
            else if (File.Exists(path))
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        }

        [Fact]
        public void IsEnabled_RespectsEachFlag()
        {
            var settings = new RommPluginSettings
            {
                CleanupAfterInstall = false,
                CleanupOnStartup = true,
                CleanupAfterSync = false,
            };

            Assert.False(RommCleanupCoordinator.IsEnabled(settings, RommCleanupTrigger.AfterInstall));
            Assert.True(RommCleanupCoordinator.IsEnabled(settings, RommCleanupTrigger.Startup));
            Assert.False(RommCleanupCoordinator.IsEnabled(settings, RommCleanupTrigger.AfterSync));
            Assert.False(RommCleanupCoordinator.IsEnabled(null, RommCleanupTrigger.Startup));
        }

        [Fact]
        public void RunAutomatic_SkipsWhenTriggerIsDisabled()
        {
            var stale = Path.Combine(_root, "_temp_" + new string('a', 32));
            Directory.CreateDirectory(stale);
            TouchStale(stale, TimeSpan.FromHours(1));

            var settings = Settings(_root);
            settings.CleanupOnStartup = false;

            var result = RommCleanupCoordinator.RunAutomatic(
                settings,
                Array.Empty<DownloadItem>(),
                _plugin,
                RommCleanupTrigger.Startup,
                force: true);

            Assert.Null(result);
            Assert.True(Directory.Exists(stale));
        }

        [Fact]
        public void RunAutomatic_SkipsWhileInstallOrDownloadIsActive()
        {
            var stale = Path.Combine(_root, "_temp_" + new string('b', 32));
            Directory.CreateDirectory(stale);
            TouchStale(stale, TimeSpan.FromHours(1));

            var queue = new List<DownloadItem>
            {
                new DownloadItem { GameId = 1, Status = DownloadStatus.WaitingInstall },
            };

            var result = RommCleanupCoordinator.RunAutomatic(
                Settings(_root), queue, _plugin, RommCleanupTrigger.Startup, force: true);

            Assert.Null(result);
            Assert.True(Directory.Exists(stale));
        }

        [Fact]
        public void RunAutomatic_RemovesStaleTempAndUnownedPart()
        {
            var stale = Path.Combine(_root, "_temp_" + new string('c', 32));
            Directory.CreateDirectory(stale);
            TouchStale(stale, TimeSpan.FromHours(1));
            var orphanPart = Path.Combine(_root, "old.zip.part");
            File.WriteAllText(orphanPart, "x");
            TouchStale(orphanPart, TimeSpan.FromHours(1));

            var result = RommCleanupCoordinator.RunAutomatic(
                Settings(_root),
                Array.Empty<DownloadItem>(),
                _plugin,
                RommCleanupTrigger.Startup,
                force: true);

            Assert.NotNull(result);
            Assert.False(Directory.Exists(stale));
            Assert.False(File.Exists(orphanPart));
            Assert.True(result.TotalRemoved >= 2);
        }

        [Fact]
        public void RunAutomatic_ProtectsKnownPartAndFailedPayload()
        {
            var knownPart = Path.Combine(_root, "active.zip.part");
            File.WriteAllText(knownPart, "x");
            TouchStale(knownPart, TimeSpan.FromHours(1));
            var failedZip = Path.Combine(_root, "failed.zip");
            File.WriteAllText(failedZip, "x");

            var queue = new List<DownloadItem>
            {
                new DownloadItem
                {
                    GameId = 1,
                    Status = DownloadStatus.Pending,
                    PartFilePath = knownPart,
                },
                new DownloadItem
                {
                    GameId = 2,
                    Status = DownloadStatus.Failed,
                    FilePath = failedZip,
                },
            };

            var result = RommCleanupCoordinator.RunAutomatic(
                Settings(_root), queue, _plugin, RommCleanupTrigger.AfterSync, force: true);

            Assert.NotNull(result);
            Assert.True(File.Exists(knownPart));
            Assert.True(File.Exists(failedZip));
            Assert.DoesNotContain(knownPart, result.Removed);
            Assert.DoesNotContain(failedZip, result.Removed);
        }

        [Fact]
        public void RunAutomatic_SkipsWhenRomsPathIsNotConfigured()
        {
            var settings = Settings("");
            var result = RommCleanupCoordinator.RunAutomatic(
                settings,
                Array.Empty<DownloadItem>(),
                _plugin,
                RommCleanupTrigger.AfterSync,
                force: true);

            Assert.Null(result);
        }

        [Theory]
        [InlineData(DownloadStatus.Downloading, true)]
        [InlineData(DownloadStatus.WaitingInstall, true)]
        [InlineData(DownloadStatus.WaitingUninstall, true)]
        [InlineData(DownloadStatus.Pending, false)]
        [InlineData(DownloadStatus.Paused, false)]
        [InlineData(DownloadStatus.Completed, false)]
        [InlineData(DownloadStatus.Installed, false)]
        [InlineData(DownloadStatus.Failed, false)]
        [InlineData(DownloadStatus.Cancelled, false)]
        public void IsActiveTransferStatus_OnlyBlocksActiveTransfers(DownloadStatus status, bool expected)
        {
            Assert.Equal(expected, RommCleanupCoordinator.IsActiveTransferStatus(status));
        }

        [Fact]
        public void HasActiveWork_TrueOnlyWhenAnItemIsActivelyDownloadingOrInstalling()
        {
            Assert.False(RommCleanupCoordinator.HasActiveWork((IEnumerable<DownloadItem>)null));
            Assert.False(RommCleanupCoordinator.HasActiveWork(new[]
            {
                new DownloadItem { GameId = 1, Status = DownloadStatus.Failed },
                new DownloadItem { GameId = 2, Status = DownloadStatus.Installed },
                new DownloadItem { GameId = 3, Status = DownloadStatus.Cancelled },
                new DownloadItem { GameId = 4, Status = DownloadStatus.Completed },
            }));
            Assert.True(RommCleanupCoordinator.HasActiveWork(new[]
            {
                new DownloadItem { GameId = 1, Status = DownloadStatus.Failed },
                new DownloadItem { GameId = 2, Status = DownloadStatus.WaitingInstall },
            }));
        }
    }
}
