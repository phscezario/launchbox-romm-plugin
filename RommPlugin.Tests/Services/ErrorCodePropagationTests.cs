using System;
using System.Collections.Generic;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Models;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class ErrorCodePropagationTests
    {
        private static DownloadItem Item(int id, DownloadStatus status, string error = null, string errorCode = null, DateTime? stamp = null)
        {
            return new DownloadItem
            {
                GameId = id,
                GameName = "Game " + id,
                Status = status,
                Error = error,
                ErrorCode = errorCode,
                StatusUpdatedAt = stamp ?? default(DateTime)
            };
        }

        [Fact]
        public void InstallStateReconciler_CarriesErrorCode()
        {
            var now = new DateTime(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc);
            var memory = new[] { Item(10, DownloadStatus.WaitingInstall, stamp: now) };
            var file = new Dictionary<int, DownloadItem>
            {
                {
                    10,
                    Item(
                        10,
                        DownloadStatus.Failed,
                        "archive incomplete",
                        RommConstants.ArchiveIncompleteMarker,
                        now.AddSeconds(1))
                }
            };

            var action = Assert.Single(InstallStateReconciler.Decide(memory, file));

            Assert.Equal(DownloadStatus.Failed, action.TargetStatus);
            Assert.Equal("archive incomplete", action.Error);
            Assert.Equal(RommConstants.ArchiveIncompleteMarker, action.ErrorCode);
        }

        [Fact]
        public void MergeForInstallSave_PreservesErrorCode()
        {
            var touched = new Dictionary<int, DownloadItem>
            {
                {
                    11,
                    Item(
                        11,
                        DownloadStatus.Failed,
                        "missing executable",
                        RommConstants.ArchiveIncompleteMarker)
                }
            };
            var onDisk = new List<DownloadItem> { Item(11, DownloadStatus.WaitingInstall) };

            var merged = DownloadStateMerger.MergeForInstallSave(touched, onDisk);

            var item = Assert.Single(merged);
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Equal("missing executable", item.Error);
            Assert.Equal(RommConstants.ArchiveIncompleteMarker, item.ErrorCode);
        }

        [Fact]
        public void MergeForQueueSave_CarriesDiskVerdictErrorCode()
        {
            var now = new DateTime(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc);
            var local = new List<DownloadItem> { Item(12, DownloadStatus.WaitingInstall, stamp: now) };
            var onDisk = new List<DownloadItem>
            {
                Item(
                    12,
                    DownloadStatus.Failed,
                    "needs config",
                    RommConstants.NeedsConfigMarker,
                    now.AddSeconds(2))
            };

            var merged = DownloadStateMerger.MergeForQueueSave(local, onDisk, null);

            Assert.Equal(DownloadStatus.Failed, merged[0].Status);
            Assert.Equal(RommConstants.NeedsConfigMarker, merged[0].ErrorCode);
            Assert.Equal("needs config", merged[0].Error);
        }
    }
}
