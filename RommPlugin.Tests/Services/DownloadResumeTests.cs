using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class DownloadResumeTests : IDisposable
    {
        private readonly string _root;
        private readonly string _stateFile;

        public DownloadResumeTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "dlresume_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _stateFile = Path.Combine(_root, "download-state.json");
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, true);
            }
            catch
            {
            }
        }

        private static byte[] BuildZip(int seed, int entries = 4, int entrySize = 64 * 1024)
        {
            var random = new Random(seed);
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (var i = 0; i < entries; i++)
                    {
                        var data = new byte[entrySize];
                        random.NextBytes(data);
                        var entry = zip.CreateEntry($"Game/file{i}.bin", CompressionLevel.NoCompression);
                        using (var s = entry.Open())
                            s.Write(data, 0, data.Length);
                    }
                }
                return ms.ToArray();
            }
        }

        private static void WaitFor(Func<bool> predicate, int timeoutSeconds = 20)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (predicate()) return;
                Thread.Sleep(50);
            }
            Assert.True(predicate(), "Timed out waiting for condition");
        }

        private sealed class RangeServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly Func<byte[]> _content;
            private readonly Task _loop;
            private readonly Func<byte[]> _plainContent;
            private readonly bool _ignoreRange;
            private volatile bool _stopped;
            public readonly List<long?> Ranges = new List<long?>();

            public RangeServer(Func<byte[]> content, Func<byte[]> plainContent = null, bool ignoreRange = false)
            {
                _content = content;
                _plainContent = plainContent ?? content;
                _ignoreRange = ignoreRange;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _loop = Task.Run(Loop);
            }

            public int Port { get; }

            private void Loop()
            {
                while (!_stopped)
                {
                    TcpClient client;
                    try { client = _listener.AcceptTcpClient(); }
                    catch { return; }

                    try
                    {
                        using (client)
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

                            var match = Regex.Match(request.ToString(), @"Range:\s*bytes=(\d+)-", RegexOptions.IgnoreCase);
                            long? from = match.Success ? long.Parse(match.Groups[1].Value) : (long?)null;
                            lock (Ranges) Ranges.Add(from);
                            if (_ignoreRange) from = null;
                            var body = from.HasValue ? _content() : _plainContent();

                            string header;
                            int offset = 0;
                            if (from.HasValue && from.Value < body.Length)
                            {
                                offset = (int)from.Value;
                                header = "HTTP/1.1 206 Partial Content\r\n" +
                                         $"Content-Range: bytes {offset}-{body.Length - 1}/{body.Length}\r\n" +
                                         $"Content-Length: {body.Length - offset}\r\n";
                            }
                            else
                            {
                                header = "HTTP/1.1 200 OK\r\n" +
                                         $"Content-Length: {body.Length}\r\n";
                            }
                            header += "Content-Type: application/zip\r\nConnection: close\r\n\r\n";

                            var headerBytes = Encoding.ASCII.GetBytes(header);
                            stream.Write(headerBytes, 0, headerBytes.Length);
                            stream.Write(body, offset, body.Length - offset);
                            stream.Flush();
                        }
                    }
                    catch
                    {
                    }
                }
            }

            public void Dispose()
            {
                _stopped = true;
                try { _listener.Stop(); } catch { }
                try { _loop.Wait(2000); } catch { }
            }
        }

        private string PartPath(string fsPath, string fsName)
        {
            var dir = Path.Combine(_root, RommConstants.RomsSubfolder, fsPath);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, fsName) + ".part";
        }

        [Fact]
        public void OverlapFor_IsCappedByBytesOnDisk()
        {
            Assert.Equal(0, ResumeOverlap.OverlapFor(0));
            Assert.Equal(1000, ResumeOverlap.OverlapFor(1000));
            Assert.Equal(ResumeOverlap.DefaultOverlapBytes, ResumeOverlap.OverlapFor(22261551801L));
        }

        [Fact]
        public void CheckPartialResponse_RejectsWrongStartOrChangedTotal()
        {
            Assert.Null(ResumeOverlap.CheckPartialResponse(100, 1000, 100, 1000));
            Assert.Null(ResumeOverlap.CheckPartialResponse(100, 1000, 100, 0));
            Assert.NotNull(ResumeOverlap.CheckPartialResponse(null, null, 100, 1000));
            Assert.NotNull(ResumeOverlap.CheckPartialResponse(0, 1000, 100, 1000));
            Assert.NotNull(ResumeOverlap.CheckPartialResponse(100, 1001, 100, 1000));
        }

        [Fact]
        public void Validator_UsesStrongEtagOnly()
        {
            Assert.Equal("\"abc\"", ResumeOverlap.ValidatorFrom(new EntityTagHeaderValue("\"abc\"")));
            Assert.Null(ResumeOverlap.ValidatorFrom(new EntityTagHeaderValue("\"abc\"", true)));
            Assert.Null(ResumeOverlap.ValidatorFrom(null));
            Assert.NotNull(ResumeOverlap.ParseValidator("\"abc\""));
            Assert.Null(ResumeOverlap.ParseValidator(null));
            Assert.Null(ResumeOverlap.ParseValidator("garbage"));
        }

        [Fact]
        public void LooksLikeCorruption_MatchesTheRealStepManiaOutput()
        {
            var real = "7-Zip exited with code 2: ERRORS:\r\nHeaders Error\r\nUnconfirmed start of archive\r\n\r\nERROR: CRC Failed : StepMania - OutFox.m3u";
            Assert.True(ArchiveTool.LooksLikeCorruption(real));
            Assert.True(ArchiveTool.LooksLikeCorruption("ERROR: Data Error : Game/file.bin"));
            Assert.False(ArchiveTool.LooksLikeCorruption("7-Zip exited with code 2: There is not enough space on the disk"));
            Assert.False(ArchiveTool.LooksLikeCorruption(null));
        }

        [Fact]
        public void TryTestArchive_CatchesDamageTheListingMisses()
        {
            var good = Path.Combine(_root, "good.zip");
            File.WriteAllBytes(good, BuildZip(1));
            Assert.True(ArchiveTool.TryTestArchive(good, out var goodError), goodError);

            var bytes = BuildZip(1);
            bytes[bytes.Length / 2] ^= 0xFF;
            var bad = Path.Combine(_root, "bad.zip");
            File.WriteAllBytes(bad, bytes);

            Assert.True(ArchiveTool.Probe(bad).IsArchive, "central directory is intact, listing passes");
            Assert.False(ArchiveTool.TryTestArchive(bad, out var badError));
            Assert.True(ArchiveTool.LooksLikeCorruption(badError), badError);
        }

        [Fact]
        public void IsReleasable_RunsFullTestOnlyForResumedZips()
        {
            var bytes = BuildZip(2);
            bytes[bytes.Length / 2] ^= 0xFF;
            var bad = Path.Combine(_root, "resumed.zip");
            File.WriteAllBytes(bad, bytes);

            Assert.True(DownloadArchiveDecider.IsReleasable(bad, true, false, out _));
            Assert.False(DownloadArchiveDecider.IsReleasable(bad, true, true, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void Resume_WithMatchingOverlap_AppendsAndPassesIntegrityTest()
        {
            var zip = BuildZip(3);
            var held = zip.Length / 2;
            File.WriteAllBytes(PartPath("WIN", "game.zip"), zip.Take(held).ToArray());

            using (var server = new RangeServer(() => zip))
            using (var service = new DownloadQueueService(_stateFile, _root, $"http://127.0.0.1:{server.Port}/", 5, autoRetryTransient: false))
            {
                service.Enqueue(201, "Game", "game.zip", "WIN");
                WaitFor(() => service.Items.Any(i => i.GameId == 201 &&
                    (i.Status == DownloadStatus.WaitingInstall || i.Status == DownloadStatus.Failed || i.Status == DownloadStatus.Pending && i.ErrorCode != null)));

                var item = service.Items.Single(i => i.GameId == 201);
                Assert.Equal(DownloadStatus.WaitingInstall, item.Status);
                Assert.Equal(zip, File.ReadAllBytes(item.FilePath));
                Assert.Equal(held, item.ResumedFromBytes);

                Assert.Equal(held - ResumeOverlap.OverlapFor(held), server.Ranges.Single());
            }
        }

        [Fact]
        public void Resume_WhenServerBuiltADifferentArchive_RestartsFromZero()
        {
            var first = BuildZip(4);
            var second = BuildZip(5);
            Assert.Equal(first.Length, second.Length);
            File.WriteAllBytes(PartPath("WIN", "game.zip"), first.Take(first.Length / 2).ToArray());

            using (var server = new RangeServer(() => second))
            using (var service = new DownloadQueueService(_stateFile, _root, $"http://127.0.0.1:{server.Port}/", 5, autoRetryTransient: false))
            {
                service.Enqueue(202, "Game", "game.zip", "WIN");
                WaitFor(() => service.Items.Any(i => i.GameId == 202 &&
                    (i.Status == DownloadStatus.WaitingInstall || i.Status == DownloadStatus.Failed)));

                var item = service.Items.Single(i => i.GameId == 202);
                Assert.Equal(DownloadStatus.WaitingInstall, item.Status);
                Assert.Equal(second, File.ReadAllBytes(item.FilePath));
                Assert.Equal(0, item.ResumedFromBytes);

                Assert.Equal(2, server.Ranges.Count);
                Assert.Equal(0L, server.Ranges[1]);
            }
        }

        [Fact]
        public void Resume_WithDamagedTail_IsCaughtBeforeInstallAndRedownloaded()
        {
            var good = BuildZip(6);
            var held = good.Length / 4;
            var spliced = (byte[])good.Clone();
            spliced[good.Length / 2] ^= 0xFF;
            File.WriteAllBytes(PartPath("WIN", "game.zip"), good.Take(held).ToArray());

            using (var server = new RangeServer(() => spliced))
            using (var service = new DownloadQueueService(_stateFile, _root, $"http://127.0.0.1:{server.Port}/", 5, autoRetryTransient: false))
            {
                service.Enqueue(203, "Game", "game.zip", "WIN");
                WaitFor(() => service.Items.Any(i => i.GameId == 203 && i.CorruptArchiveAttempts > 0));

                var item = service.Items.Single(i => i.GameId == 203);
                Assert.NotEqual(DownloadStatus.WaitingInstall, item.Status);
                Assert.Equal(DownloadStatus.Pending, item.Status);
                Assert.Equal(RommConstants.CorruptArchiveMarker, item.ErrorCode);
                Assert.Equal(1, item.CorruptArchiveAttempts);
                Assert.Equal(0, item.ResumedFromBytes);
                Assert.False(File.Exists(item.FilePath), "the broken archive must be deleted");
            }
        }

        [Fact]
        public void Fresh_AsksForRangeFromZero_AndGetsTheCachedZip()
        {
            var cached = BuildZip(10);
            var stream = BuildZip(11, entries: 5);

            using (var server = new RangeServer(() => cached, () => stream))
            using (var service = new DownloadQueueService(_stateFile, _root, $"http://127.0.0.1:{server.Port}/", 5, autoRetryTransient: false))
            {
                service.Enqueue(207, "Game", "game.zip", "WIN");
                WaitFor(() => service.Items.Any(i => i.GameId == 207 &&
                    (i.Status == DownloadStatus.WaitingInstall || i.Status == DownloadStatus.Failed)));

                var item = service.Items.Single(i => i.GameId == 207);
                Assert.Equal(DownloadStatus.WaitingInstall, item.Status);
                Assert.Equal(cached, File.ReadAllBytes(item.FilePath));
                Assert.Equal(cached.Length, item.TotalBytes);
                Assert.Equal(0, item.ResumedFromBytes);
                Assert.Equal(0L, server.Ranges.Single());
            }
        }

        [Fact]
        public void Fresh_WhenServerIgnoresRange_FallsBackToThePlainResponse()
        {
            var zip = BuildZip(12);

            using (var server = new RangeServer(() => zip, ignoreRange: true))
            using (var service = new DownloadQueueService(_stateFile, _root, $"http://127.0.0.1:{server.Port}/", 5, autoRetryTransient: false))
            {
                service.Enqueue(208, "Game", "game.zip", "WIN");
                WaitFor(() => service.Items.Any(i => i.GameId == 208 &&
                    (i.Status == DownloadStatus.WaitingInstall || i.Status == DownloadStatus.Failed)));

                var item = service.Items.Single(i => i.GameId == 208);
                Assert.Equal(DownloadStatus.WaitingInstall, item.Status);
                Assert.Equal(zip, File.ReadAllBytes(item.FilePath));
                Assert.Single(server.Ranges);
            }
        }

        [Fact]
        public void PartFromTheOldStream_RestartsOnceAndFinishesFromTheCachedZip()
        {
            var cached = BuildZip(13);
            var dir = Path.Combine(_root, RommConstants.RomsSubfolder, "WIN");
            Directory.CreateDirectory(dir);
            var zipPath = Path.Combine(dir, "game.zip");
            File.WriteAllBytes(zipPath + ".part", BuildZip(14).Take(cached.Length / 2).ToArray());

            var stale = new DownloadItem
            {
                GameId = 209,
                GameName = "Game",
                FsName = "game.zip",
                FsPath = "WIN",
                FilePath = zipPath,
                PartFilePath = zipPath + ".part",
                Status = DownloadStatus.Pending,
                TotalBytes = cached.Length + 1000,
                BytesReceived = cached.Length / 2,
                StatusUpdatedAt = DateTime.UtcNow.AddMinutes(-1)
            };
            File.WriteAllText(_stateFile, JsonConvert.SerializeObject(
                new DownloadState { Items = new List<DownloadItem> { stale } }, Formatting.Indented));

            using (var server = new RangeServer(() => cached))
            using (var service = new DownloadQueueService(_stateFile, _root, $"http://127.0.0.1:{server.Port}/", 5, autoRetryTransient: false))
            {
                service.LoadState();
                service.StartNext();
                WaitFor(() => service.Items.Any(i => i.GameId == 209 &&
                    (i.Status == DownloadStatus.WaitingInstall || i.Status == DownloadStatus.Failed)));

                var item = service.Items.Single(i => i.GameId == 209);
                Assert.Equal(DownloadStatus.WaitingInstall, item.Status);
                Assert.Equal(cached, File.ReadAllBytes(item.FilePath));
                Assert.Equal(cached.Length, item.TotalBytes);
                Assert.Equal(2, server.Ranges.Count);
                Assert.Equal(0L, server.Ranges[1]);
            }
        }

        private DownloadItem WriteWaitingInstall(int gameId, string zipPath, int corruptAttempts)
        {
            var item = new DownloadItem
            {
                GameId = gameId,
                GameName = "Game",
                FsName = "game.zip",
                FsPath = "WIN",
                FilePath = zipPath,
                PartFilePath = zipPath + ".part",
                Status = DownloadStatus.WaitingInstall,
                CorruptArchiveAttempts = corruptAttempts,
                StatusUpdatedAt = DateTime.UtcNow.AddMinutes(-1)
            };
            var state = new DownloadState { Items = new List<DownloadItem> { item } };
            File.WriteAllText(_stateFile, JsonConvert.SerializeObject(state, Formatting.Indented));
            return item;
        }

        [Fact]
        public void RequeueCorruptArchive_DeletesArchiveAndSchedulesFreshDownload()
        {
            var zipPath = Path.Combine(_root, "game.zip");
            File.WriteAllBytes(zipPath, BuildZip(7));
            File.WriteAllBytes(zipPath + ".part", new byte[] { 1, 2, 3 });
            WriteWaitingInstall(204, zipPath, 0);

            using (var service = new DownloadQueueService(_stateFile, _root, "http://127.0.0.1:9/", 5, autoRetryTransient: false))
            {
                service.LoadState();
                Assert.True(service.RequeueCorruptArchive(204, "CRC Failed"));

                var item = service.Items.Single(i => i.GameId == 204);
                Assert.Equal(DownloadStatus.Pending, item.Status);
                Assert.Equal(1, item.CorruptArchiveAttempts);
                Assert.False(RetryPolicy.IsTerminalBlocked(item));
                Assert.False(File.Exists(zipPath));
                Assert.False(File.Exists(zipPath + ".part"));
            }
        }

        [Fact]
        public void RequeueCorruptArchive_ActuallyStartsTheRedownloadOnItsOwn()
        {
            var zip = BuildZip(9);
            var dir = Path.Combine(_root, RommConstants.RomsSubfolder, "WIN");
            Directory.CreateDirectory(dir);
            var zipPath = Path.Combine(dir, "game.zip");
            File.WriteAllBytes(zipPath, zip);
            WriteWaitingInstall(206, zipPath, 0);

            using (var server = new RangeServer(() => zip))
            using (var service = new DownloadQueueService(_stateFile, _root, $"http://127.0.0.1:{server.Port}/", 5, autoRetryTransient: false))
            {
                service.LoadState();
                Assert.True(service.RequeueCorruptArchive(206, "CRC Failed"));

                WaitFor(() => service.Items.Any(i => i.GameId == 206 && i.Status == DownloadStatus.WaitingInstall), 60);
                Assert.Equal(0L, server.Ranges.Single());
                Assert.Equal(zip, File.ReadAllBytes(service.Items.Single(i => i.GameId == 206).FilePath));
            }
        }

        [Fact]
        public void RequeueCorruptArchive_GivesUpAfterTheCap()
        {
            var zipPath = Path.Combine(_root, "game.zip");
            File.WriteAllBytes(zipPath, BuildZip(8));
            WriteWaitingInstall(205, zipPath, RommConstants.MaxCorruptArchiveRedownloads - 1);

            using (var service = new DownloadQueueService(_stateFile, _root, "http://127.0.0.1:9/", 5, autoRetryTransient: false))
            {
                service.LoadState();
                Assert.True(service.RequeueCorruptArchive(205, "CRC Failed"));

                var item = service.Items.Single(i => i.GameId == 205);
                Assert.Equal(DownloadStatus.Failed, item.Status);
                Assert.True(RetryPolicy.IsTerminalBlocked(item));
            }
        }

        [Fact]
        public void RequeueCorruptArchive_UnknownItemReturnsFalse()
        {
            using (var service = new DownloadQueueService(_stateFile, _root, "http://127.0.0.1:9/", 5, autoRetryTransient: false))
            {
                Assert.False(service.RequeueCorruptArchive(999, "x"));
            }
        }
    }
}
