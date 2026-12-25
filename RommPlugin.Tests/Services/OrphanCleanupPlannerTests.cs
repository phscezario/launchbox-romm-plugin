using System;
using System.IO;
using System.Linq;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class OrphanCleanupPlannerTests : IDisposable
    {
        private readonly string _root;
        private readonly string _plugin;

        public OrphanCleanupPlannerTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "orphanplan_" + Guid.NewGuid().ToString("N"));
            _plugin = Path.Combine(_root, "plugin");
            Directory.CreateDirectory(_root);
            Directory.CreateDirectory(_plugin);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        private static void TouchStale(string path, TimeSpan age)
        {
            if (Directory.Exists(path))
                Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
            else if (File.Exists(path))
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        }

        [Fact]
        public void DryRun_ListsButNeverDeletes()
        {
            var failed = Path.Combine(_root, "failed.zip");
            File.WriteAllText(failed, "partial");

            var plan = RommOrphanCleanupPlanner.Build(new OrphanCleanupOptions
            {
                RomsRoot = _root,
                PluginFolder = _plugin,
                QueueItems = new[]
                {
                    new DownloadItem
                    {
                        GameId = 1,
                        Status = DownloadStatus.Failed,
                        FilePath = failed,
                        PartFilePath = failed + ".part",
                    }
                },
            });

            Assert.Contains(plan.Entries, e => e.Path == failed && e.Reason == "FailedDownload");

            var result = RommOrphanCleanupPlanner.Execute(plan, _root, _plugin, dryRun: true);

            Assert.True(File.Exists(failed));
            Assert.Equal(0, result.TotalRemoved);
            Assert.Contains(failed, result.Planned);
        }

        [Fact]
        public void Execute_RemovesFailedDownload_ButProtectsActiveRecord()
        {
            var failed = Path.Combine(_root, "failed.zip");
            File.WriteAllText(failed, "partial");
            var installed = Path.Combine(_root, "installed.zip");
            File.WriteAllText(installed, "rom");

            var plan = RommOrphanCleanupPlanner.Build(new OrphanCleanupOptions
            {
                RomsRoot = _root,
                PluginFolder = _plugin,
                QueueItems = new[]
                {
                    new DownloadItem
                    {
                        GameId = 1,
                        Status = DownloadStatus.Failed,
                        FilePath = failed,
                    },
                    new DownloadItem
                    {
                        GameId = 2,
                        Status = DownloadStatus.Failed,
                        FilePath = installed,
                    },
                },
                InstalledRecords = new[]
                {
                    new InstalledGameRecord
                    {
                        RommGameId = 2,
                        InstalledPath = installed,
                    },
                },
            });

            var result = RommOrphanCleanupPlanner.Execute(plan, _root, _plugin, dryRun: false);

            Assert.False(File.Exists(failed));
            Assert.True(File.Exists(installed));
            Assert.Equal(1, result.TotalRemoved);
        }

        [Fact]
        public void ActiveQueueItem_IsNeverTreatedAsOrphan()
        {
            var active = Path.Combine(_root, "active.zip");
            File.WriteAllText(active, "partial");

            var plan = RommOrphanCleanupPlanner.Build(new OrphanCleanupOptions
            {
                RomsRoot = _root,
                PluginFolder = _plugin,
                QueueItems = new[]
                {
                    new DownloadItem
                    {
                        GameId = 1,
                        Status = DownloadStatus.Downloading,
                        FilePath = active,
                        PartFilePath = active + ".part",
                    }
                },
            });

            Assert.DoesNotContain(plan.Entries, e => e.Path == active);
            RommOrphanCleanupPlanner.Execute(plan, _root, _plugin, dryRun: false);
            Assert.True(File.Exists(active));
        }

        [Fact]
        public void StagingDirsAndTempState_OnlyWhenStale()
        {
            var stale = Path.Combine(_root, "_temp_" + new string('a', 32));
            Directory.CreateDirectory(stale);
            TouchStale(stale, TimeSpan.FromHours(2));
            var fresh = Path.Combine(_root, "_temp_" + new string('b', 32));
            Directory.CreateDirectory(fresh);

            var stateTmp = Path.Combine(_plugin, "download-state.abc.tmp");
            File.WriteAllText(stateTmp, "x");
            TouchStale(stateTmp, TimeSpan.FromHours(2));

            var plan = RommOrphanCleanupPlanner.Build(new OrphanCleanupOptions
            {
                RomsRoot = _root,
                PluginFolder = _plugin,
                StaleAge = TimeSpan.FromMinutes(15),
            });

            Assert.Contains(plan.Entries, e => e.Path == stale);
            Assert.Contains(plan.Entries, e => e.Path == stateTmp);
            Assert.DoesNotContain(plan.Entries, e => e.Path == fresh);
        }

        [Fact]
        public void BuildForGame_OnlyTargetsOwnFailedArtifacts_AndNeverScansStaging()
        {
            var targetFailed = Path.Combine(_root, "target-failed.zip");
            var targetPart = Path.Combine(_root, "target-failed.zip.part");
            var targetFolder = Path.Combine(_root, "target-extract");
            var otherFailed = Path.Combine(_root, "other-failed.zip");
            var protectedInstalled = Path.Combine(_root, "target-installed.zip");
            var activeDownload = Path.Combine(_root, "target-active.zip");
            var staging = Path.Combine(_root, "_temp_" + new string('d', 32));

            File.WriteAllText(targetFailed, "failed");
            File.WriteAllText(targetPart, "part");
            Directory.CreateDirectory(targetFolder);
            File.WriteAllText(Path.Combine(targetFolder, "x.bin"), "x");
            File.WriteAllText(otherFailed, "failed");
            File.WriteAllText(protectedInstalled, "installed");
            File.WriteAllText(activeDownload, "active");
            Directory.CreateDirectory(staging);
            TouchStale(staging, TimeSpan.FromHours(2));

            var options = new OrphanCleanupOptions
            {
                RomsRoot = _root,
                PluginFolder = _plugin,
                QueueItems = new[]
                {
                    new DownloadItem
                    {
                        GameId = 1,
                        Status = DownloadStatus.Failed,
                        FilePath = targetFailed,
                        PartFilePath = targetPart,
                        InstalledPath = targetFolder,
                    },
                    new DownloadItem
                    {
                        GameId = 2,
                        Status = DownloadStatus.Failed,
                        FilePath = otherFailed,
                    },
                    new DownloadItem
                    {
                        GameId = 1,
                        Status = DownloadStatus.Installed,
                        FilePath = protectedInstalled,
                    },
                    new DownloadItem
                    {
                        GameId = 1,
                        Status = DownloadStatus.Downloading,
                        FilePath = activeDownload,
                    },
                },
                InstalledRecords = new[]
                {
                    new InstalledGameRecord
                    {
                        RommGameId = 1,
                        InstalledPath = protectedInstalled,
                    },
                },
            };

            var plan = RommOrphanCleanupPlanner.BuildForGame(options, 1);

            Assert.Contains(plan.Entries, e => e.Path == targetFailed && e.Reason == "FailedDownload");
            Assert.Contains(plan.Entries, e => e.Path == targetPart && e.Reason == "FailedPart");
            Assert.Contains(plan.Entries, e => e.Path == targetFolder && e.IsDirectory && e.Reason == "FailedInstall");
            Assert.DoesNotContain(plan.Entries, e => e.Path == otherFailed);
            Assert.DoesNotContain(plan.Entries, e => e.Path == protectedInstalled);
            Assert.DoesNotContain(plan.Entries, e => e.Path == activeDownload);
            Assert.DoesNotContain(plan.Entries, e => e.Path == staging);

            var result = RommOrphanCleanupPlanner.Execute(plan, _root, _plugin, dryRun: false);

            Assert.False(File.Exists(targetFailed));
            Assert.False(File.Exists(targetPart));
            Assert.False(Directory.Exists(targetFolder));
            Assert.True(File.Exists(otherFailed));
            Assert.True(File.Exists(protectedInstalled));
            Assert.True(File.Exists(activeDownload));
            Assert.True(Directory.Exists(staging));
            Assert.Equal(3, result.TotalRemoved);
        }

        [Fact]
        public void BuildForGame_ProtectsInstalledRecordOwningTargetFailedPath()
        {
            var protectedPath = Path.Combine(_root, "kept.zip");
            File.WriteAllText(protectedPath, "keep");

            var plan = RommOrphanCleanupPlanner.BuildForGame(new OrphanCleanupOptions
            {
                RomsRoot = _root,
                PluginFolder = _plugin,
                QueueItems = new[]
                {
                    new DownloadItem
                    {
                        GameId = 7,
                        Status = DownloadStatus.Cancelled,
                        FilePath = protectedPath,
                    },
                },
                InstalledRecords = new[]
                {
                    new InstalledGameRecord
                    {
                        RommGameId = 7,
                        InstalledPath = protectedPath,
                    },
                },
            }, 7);

            Assert.Empty(plan.Entries);
        }

        [Fact]
        public void BuildForGame_ProtectsNestedActiveFileAndOtherGamesFailedPaths()
        {
            var failedFolder = Path.Combine(_root, "failed-folder");
            Directory.CreateDirectory(failedFolder);
            var activeInside = Path.Combine(failedFolder, "active.zip");
            File.WriteAllText(activeInside, "active");
            var shared = Path.Combine(_root, "shared.zip");
            File.WriteAllText(shared, "shared");

            var plan = RommOrphanCleanupPlanner.BuildForGame(new OrphanCleanupOptions
            {
                RomsRoot = _root,
                PluginFolder = _plugin,
                QueueItems = new[]
                {
                    new DownloadItem
                    {
                        GameId = 1,
                        Status = DownloadStatus.Failed,
                        InstalledPath = failedFolder,
                        FilePath = shared,
                    },
                    new DownloadItem
                    {
                        GameId = 2,
                        Status = DownloadStatus.Failed,
                        FilePath = shared,
                    },
                },
                InstalledRecords = new[]
                {
                    new InstalledGameRecord
                    {
                        RommGameId = 3,
                        InstalledPath = activeInside,
                    },
                },
            }, 1);

            Assert.Empty(plan.Entries);
            Assert.True(Directory.Exists(failedFolder));
            Assert.True(File.Exists(activeInside));
            Assert.True(File.Exists(shared));
        }

        [Fact]
        public void FailedInstallPathThatIsAFile_IsPlannedAndDeletedAsFile()
        {
            var failedFile = Path.Combine(_root, "failed-install.bin");
            File.WriteAllText(failedFile, "partial");

            var plan = RommOrphanCleanupPlanner.Build(new OrphanCleanupOptions
            {
                RomsRoot = _root,
                PluginFolder = _plugin,
                QueueItems = new[]
                {
                    new DownloadItem
                    {
                        GameId = 5,
                        Status = DownloadStatus.Failed,
                        InstalledPath = failedFile,
                    },
                },
            });

            Assert.Contains(plan.Entries, e => e.Path == failedFile && !e.IsDirectory);
            var result = RommOrphanCleanupPlanner.Execute(plan, _root, _plugin, dryRun: false);
            Assert.False(File.Exists(failedFile));
            Assert.Equal(1, result.TotalRemoved);
        }

        [Fact]
        public void NeverEscapesTheRomsRoot()
        {
            var outside = Path.Combine(Path.GetTempPath(), "orphanplan_outside_" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(outside, "keep");
            try
            {
                var plan = RommOrphanCleanupPlanner.Build(new OrphanCleanupOptions
                {
                    RomsRoot = _root,
                    PluginFolder = _plugin,
                    QueueItems = new[]
                    {
                        new DownloadItem
                        {
                            GameId = 1,
                            Status = DownloadStatus.Failed,
                            FilePath = outside,
                        }
                    },
                });

                Assert.DoesNotContain(plan.Entries, e => e.Path == outside);
            }
            finally
            {
                try { File.Delete(outside); } catch { }
            }
        }
    }
}
