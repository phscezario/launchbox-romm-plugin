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
