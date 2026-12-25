using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class DownloadQueueServiceTerminalTests : IDisposable
    {
        private readonly string _root;
        private readonly string _stateFile;
        private readonly DownloadQueueService _service;

        public DownloadQueueServiceTerminalTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "queueterm_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _stateFile = Path.Combine(_root, "download-state.json");
            _service = new DownloadQueueService(_stateFile, _root, "http://127.0.0.1:9/", 5, autoRetryTransient: false);
        }

        public void Dispose()
        {
            try { _service?.Dispose(); } catch { }
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, true);
            }
            catch
            {
            }
        }

        private static void WriteTerminalState(string path, int gameId, string errorCode, string error)
        {
            var state = new DownloadState
            {
                Items = new List<DownloadItem>
                {
                    new DownloadItem
                    {
                        GameId = gameId,
                        GameName = "Game",
                        FsName = "game.chd",
                        FsPath = "PS1",
                        Status = DownloadStatus.Failed,
                        Error = error,
                        ErrorCode = errorCode,
                        StatusUpdatedAt = DateTime.UtcNow.AddMinutes(-1)
                    }
                }
            };
            File.WriteAllText(path, JsonConvert.SerializeObject(state, Formatting.Indented));
        }

        private static void WaitFor(Func<bool> predicate, int timeoutSeconds = 15)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (predicate()) return;
                System.Threading.Thread.Sleep(50);
            }
            Assert.True(predicate(), "Timed out waiting for condition");
        }

        [Fact]
        public void MarkInstallFailed_PreservesTerminalVerdict()
        {
            _service.Enqueue(101, "Game", "game.chd", "PS1");
            var item = _service.Items.Single(i => i.GameId == 101);
            item.Status = DownloadStatus.WaitingInstall;
            item.Error = "archive is incomplete: _launchbox.json points to missing executable 'run.exe'";
            item.ErrorCode = RommConstants.ArchiveIncompleteMarker;
            item.CompletedAt = DateTime.UtcNow;

            _service.MarkInstallFailed(101, "Install failed (check log)", "InstallFailed");

            var failed = _service.Items.Single(i => i.GameId == 101);
            Assert.Equal(DownloadStatus.Failed, failed.Status);
            Assert.Equal(RommConstants.ArchiveIncompleteMarker, failed.ErrorCode);
            Assert.Contains("missing executable", failed.Error);
            Assert.Null(failed.CompletedAt);
            Assert.Null(failed.NextRetryAt);
            Assert.True(RetryPolicy.IsTerminalBlocked(failed));
        }

        [Fact]
        public void MarkInstallFailed_GenericFailureStoresErrorAndCode()
        {
            _service.Enqueue(102, "Game", "game.chd", "PS1");
            var item = _service.Items.Single(i => i.GameId == 102);
            item.Status = DownloadStatus.WaitingInstall;

            _service.MarkInstallFailed(102, "Kernel panic", "InstallFailed");

            var failed = _service.Items.Single(i => i.GameId == 102);
            Assert.Equal(DownloadStatus.Failed, failed.Status);
            Assert.Equal("Kernel panic", failed.Error);
            Assert.Equal("InstallFailed", failed.ErrorCode);
            Assert.False(RetryPolicy.IsTerminalBlocked(failed));
        }

        [Fact]
        public void Enqueue_DoesNotResetTerminalBlockedItemInMemory()
        {
            _service.Enqueue(103, "Game", "game.chd", "PS1");
            var item = _service.Items.Single(i => i.GameId == 103);
            item.Status = DownloadStatus.Failed;
            item.Error = "missing archive";
            item.ErrorCode = RommConstants.ArchiveIncompleteMarker;

            _service.Enqueue(103, "Game", "game.chd", "PS1");

            var rows = _service.Items.Where(i => i.GameId == 103).ToList();
            var kept = Assert.Single(rows);
            Assert.Equal(DownloadStatus.Failed, kept.Status);
            Assert.Equal(RommConstants.ArchiveIncompleteMarker, kept.ErrorCode);
        }

        [Fact]
        public void Enqueue_DoesNotResetTerminalBlockedItemOnDisk()
        {
            WriteTerminalState(_stateFile, 104, RommConstants.NeedsConfigMarker, RommConstants.NeedsConfigMarker);
            _service.LoadState();

            _service.Enqueue(104, "Game", "game.chd", "PS1");

            var kept = Assert.Single(_service.Items, i => i.GameId == 104);
            Assert.Equal(DownloadStatus.Failed, kept.Status);
            Assert.Equal(RommConstants.NeedsConfigMarker, kept.ErrorCode);
            var saved = JsonConvert.DeserializeObject<DownloadState>(File.ReadAllText(_stateFile));
            var disk = saved.Items.Single(i => i.GameId == 104);
            Assert.Equal(DownloadStatus.Failed, disk.Status);
            Assert.Equal(RommConstants.NeedsConfigMarker, disk.ErrorCode);
        }

        [Fact]
        public void RetryAndRetryInstall_AreBlockedForTerminalVerdict()
        {
            WriteTerminalState(_stateFile, 105, RommConstants.CorruptArchiveMarker, "still corrupt");
            _service.LoadState();
            var item = _service.Items.Single(i => i.GameId == 105);

            _service.Retry(105);
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Equal(RommConstants.CorruptArchiveMarker, item.ErrorCode);

            _service.RetryInstall(105);
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Equal(RommConstants.CorruptArchiveMarker, item.ErrorCode);
        }

        [Fact]
        public void ForceRetry_ClearsTerminalMarkerAndAttemptsFreshDownload()
        {
            WriteTerminalState(_stateFile, 106, RommConstants.ArchiveIncompleteMarker, "archive incomplete");
            _service.LoadState();
            var item = _service.Items.Single(i => i.GameId == 106);
            item.CorruptArchiveAttempts = 3;

            _service.ForceRetry(106);

            Assert.Equal(0, item.CorruptArchiveAttempts);
            WaitFor(() => item.Status == DownloadStatus.Failed && item.ErrorCode != null);
            Assert.False(RetryPolicy.IsTerminalBlocked(item));
            Assert.NotEqual(RommConstants.ArchiveIncompleteMarker, item.ErrorCode);
            Assert.NotEqual("archive incomplete", item.Error);
        }

        [Fact]
        public async Task Download_UnwrapsLegacyEnvelopeBeforeWaitingInstall()
        {
            var rawBytes = Encoding.UTF8.GetBytes("raw-chd-bytes");
            byte[] envelopeBytes;
            using (var ms = new MemoryStream())
            {
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entry = zip.CreateEntry("roms/PS1/game.chd");
                    using (var s = entry.Open())
                        s.Write(rawBytes, 0, rawBytes.Length);
                }
                envelopeBytes = ms.ToArray();
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var server = Task.Run(() =>
            {
                try
                {
                    using (var client = listener.AcceptTcpClient())
                    using (var stream = client.GetStream())
                    {
                        var buffer = new byte[4096];
                        var request = new StringBuilder();
                        while (!request.ToString().Contains("\r\n\r\n"))
                        {
                            var read = stream.Read(buffer, 0, buffer.Length);
                            if (read <= 0) break;
                            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                        }

                        var header = $"HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: {envelopeBytes.Length}\r\nConnection: close\r\n\r\n";
                        var headerBytes = Encoding.ASCII.GetBytes(header);
                        stream.Write(headerBytes, 0, headerBytes.Length);
                        stream.Write(envelopeBytes, 0, envelopeBytes.Length);
                        stream.Flush();
                    }
                }
                catch
                {
                }
            });

            var service = new DownloadQueueService(
                _stateFile, _root, $"http://127.0.0.1:{port}/", 5, autoRetryTransient: false);
            try
            {
                service.Enqueue(107, "Game", "game.chd", "PS1");

                WaitFor(() =>
                {
                    var row = service.Items.FirstOrDefault(i => i.GameId == 107);
                    return row != null && row.Status == DownloadStatus.WaitingInstall;
                }, 20);

                await server;

                var item = service.Items.Single(i => i.GameId == 107);
                var platformDir = Path.Combine(_root, "romm", "PS1");
                var expected = Path.Combine(platformDir, "game.chd");

                Assert.Equal(expected, item.FilePath);
                Assert.True(File.Exists(expected));
                Assert.Equal(rawBytes, File.ReadAllBytes(expected));
                Assert.False(File.Exists(expected + ".zip"));
                Assert.False(File.Exists(expected + ".part"));
                Assert.False(Directory.Exists(platformDir) &&
                    Directory.GetDirectories(platformDir, ".romm_unwrap_*").Any());
            }
            finally
            {
                try { service.Dispose(); } catch { }
                try { listener.Stop(); } catch { }
            }
        }
    }
}
