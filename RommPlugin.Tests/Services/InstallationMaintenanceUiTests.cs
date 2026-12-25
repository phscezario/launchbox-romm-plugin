using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Moq;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using RommPlugin.UI.Helpers;
using Xunit;

namespace RommPlugin.Tests.Services
{
    [Collection("Locale")]
    public class InstallationMaintenanceUiTests : IDisposable
    {
        private readonly string _root;

        public InstallationMaintenanceUiTests()
        {
            LocaleFixture.EnsureInitialized();
            _root = Path.Combine(Path.GetTempPath(), "maintui_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        [Fact]
        public void VerifyNormalizeTargets_DeduplicatesAndDropsNulls_PreservingOrder()
        {
            var target = new VerifyInstallationTarget { GameId = 1, Title = "A" };
            var normalized = VerifyInstallationAction.NormalizeTargets(new[]
            {
                target,
                null,
                new VerifyInstallationTarget { GameId = 1, Title = "A duplicated" },
                new VerifyInstallationTarget { GameId = 2, Title = "B" },
            });

            Assert.Equal(2, normalized.Count);
            Assert.Same(target, normalized[0]);
            Assert.Equal(2, normalized[1].GameId);
        }

        [Fact]
        public void VerifyFindActiveTargets_BlocksOnlyActivelyDownloadingOrInstallingSelectedGames()
        {
            var targets = Enumerable.Range(1, 8)
                .Select(id => new VerifyInstallationTarget { GameId = id, Title = "Game " + id })
                .ToList();

            var queue = new List<DownloadItem>
            {
                new DownloadItem { GameId = 1, Status = DownloadStatus.Downloading },
                new DownloadItem { GameId = 2, Status = DownloadStatus.WaitingInstall },
                new DownloadItem { GameId = 3, Status = DownloadStatus.WaitingUninstall },
                new DownloadItem { GameId = 4, Status = DownloadStatus.Failed },
                new DownloadItem { GameId = 5, Status = DownloadStatus.Cancelled },
                new DownloadItem { GameId = 6, Status = DownloadStatus.Installed },
                new DownloadItem { GameId = 7, Status = DownloadStatus.Completed },
                new DownloadItem { GameId = 8, Status = DownloadStatus.Pending },
                new DownloadItem { GameId = 99, Status = DownloadStatus.Downloading },
            };

            var active = VerifyInstallationAction.FindActiveTargets(targets, queue);

            Assert.Equal(new[] { 1, 2, 3 }, active.Select(t => t.GameId).ToArray());
        }

        [Fact]
        public void VerifyFormatSummary_ReportsOkFixedFailedPartialErrorAndCleanupWarning()
        {
            var results = new[]
            {
                new VerifyInstallationResult
                {
                    GameId = 1,
                    Title = "Zelda",
                    Fix = new InstallationFixResult(),
                },
                new VerifyInstallationResult
                {
                    GameId = 2,
                    Title = "Mario",
                    Fix = new InstallationFixResult
                    {
                        Wrapper = new LegacyWrapperRepairSummary { Repaired = 2 },
                    },
                },
                new VerifyInstallationResult
                {
                    GameId = 3,
                    Title = "Metroid",
                    Fix = new InstallationFixResult
                    {
                        Wrapper = new LegacyWrapperRepairSummary { Failed = 1 },
                    },
                },
                new VerifyInstallationResult
                {
                    GameId = 4,
                    Title = "Kirby",
                    Fix = new InstallationFixResult
                    {
                        Wrapper = new LegacyWrapperRepairSummary { Repaired = 1, Failed = 1 },
                    },
                },
                new VerifyInstallationResult
                {
                    GameId = 5,
                    Title = "Link",
                    Error = "boom",
                },
                new VerifyInstallationResult
                {
                    GameId = 6,
                    Title = "Samus",
                    Fix = new InstallationFixResult(),
                    CleanupWarning = "cleanup skipped",
                },
            };

            var summary = VerifyInstallationAction.FormatSummary(results);

            Assert.Contains("Zelda: installation OK.", summary);
            Assert.Contains("Mario: Fixed: 2 adjustment(s).", summary);
            Assert.Contains("Metroid: could not repair 1 item(s). Check the log.", summary);
            Assert.Contains("Kirby: fixed 1 item(s), but 1 repair(s) failed. Check the log.", summary);
            Assert.Contains("Link: verification failed: boom", summary);
            Assert.Contains("Samus: installation OK. cleanup skipped", summary);
        }

        [Fact]
        public void VerifyFormatSummary_EmptyOrNull_ReturnsEmpty()
        {
            Assert.Equal("", VerifyInstallationAction.FormatSummary(null));
            Assert.Equal("", VerifyInstallationAction.FormatSummary(new VerifyInstallationResult[0]));
        }

        [Fact]
        public void InstallationFixResult_CountsEveryAdjustmentCategory()
        {
            var result = new InstallationFixResult
            {
                Wrapper = new LegacyWrapperRepairSummary { Repaired = 2, Failed = 1 },
                Flags = new InstallFlagRepairSummary
                {
                    Repaired = 1,
                    RecordsRepaired = 2,
                    QueueRepaired = 3,
                    Requeued = 4,
                    Cleared = 5,
                },
                OrphansRemoved = 6,
            };

            Assert.Equal(2 + 1 + 2 + 3 + 5, result.Repaired);
            Assert.Equal(1, result.Failed);
            Assert.Equal(4, result.Requeued);
            Assert.Equal(result.Repaired + result.Requeued + 6, result.TotalAdjustments);
        }

        [Fact]
        public void MaintenanceGate_AllowsOnlyOneConcurrentAction()
        {
            Assert.True(InstallationMaintenanceGate.TryEnter());
            try
            {
                Assert.False(InstallationMaintenanceGate.TryEnter());
            }
            finally
            {
                InstallationMaintenanceGate.Exit();
            }

            Assert.True(InstallationMaintenanceGate.TryEnter());
            InstallationMaintenanceGate.Exit();
        }

        [Fact]
        public void MaintenanceSupport_ActiveStatusAndQueueSnapshot()
        {
            Assert.True(InstallationMaintenanceSupport.IsActiveStatus(DownloadStatus.Downloading));
            Assert.True(InstallationMaintenanceSupport.IsActiveStatus(DownloadStatus.WaitingInstall));
            Assert.True(InstallationMaintenanceSupport.IsActiveStatus(DownloadStatus.WaitingUninstall));
            Assert.False(InstallationMaintenanceSupport.IsActiveStatus(DownloadStatus.Failed));
            Assert.False(InstallationMaintenanceSupport.IsActiveStatus(DownloadStatus.Cancelled));
            Assert.False(InstallationMaintenanceSupport.IsActiveStatus(DownloadStatus.Installed));

            var items = new List<DownloadItem>
            {
                new DownloadItem { GameId = 1, Status = DownloadStatus.Installed },
            };
            Assert.False(InstallationMaintenanceSupport.HasActiveWork(items));
            items.Add(new DownloadItem { GameId = 2, Status = DownloadStatus.Downloading });
            Assert.True(InstallationMaintenanceSupport.HasActiveWork(items));

            var queue = new Mock<IDownloadQueueService>();
            queue.SetupGet(q => q.Items).Returns(items);

            Assert.True(InstallationMaintenanceSupport.TryGetQueueItems(queue.Object, out var snapshot, out var error));
            Assert.Null(error);
            Assert.Equal(2, snapshot.Count);

            queue.SetupGet(q => q.Items).Throws(new InvalidOperationException("disk busy"));
            Assert.False(InstallationMaintenanceSupport.TryGetQueueItems(queue.Object, out _, out var failure));
            Assert.Contains("disk busy", failure);
        }

        [Fact]
        public void GameManagerClear_OnlyClearsLists_NeverScansOrDeletesOrphanFiles()
        {
            // An orphan-looking file that a previous Clear implementation would
            // have swept. Clear must leave it untouched.
            var orphan = Path.Combine(_root, "leftover.zip");
            File.WriteAllText(orphan, "orphan");

            var queue = new Mock<IDownloadQueueService>(MockBehavior.Strict);
            queue.Setup(q => q.ClearCompleted());
            var installed = new Mock<IInstalledGamesService>(MockBehavior.Strict);
            installed.Setup(s => s.RemoveUninstalled());

            GameManagerListClearer.ClearCompletedAndUninstalled(queue.Object, installed.Object);

            queue.Verify(q => q.ClearCompleted(), Times.Once);
            installed.Verify(s => s.RemoveUninstalled(), Times.Once);
            Assert.True(File.Exists(orphan));
        }

        [Fact]
        public void GameManagerClear_ToleratesNullServices()
        {
            GameManagerListClearer.ClearCompletedAndUninstalled(null, null);
        }
    }
}
