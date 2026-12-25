using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RommPlugin.Core.Helpers;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class DownloadStateIOTests : IDisposable
    {
        private readonly string _dir;

        public DownloadStateIOTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "stateio_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void Read_MissingFile_IsSuccessfulEmptyState()
        {
            var path = Path.Combine(_dir, "download-state.json");

            var read = DownloadStateIO.Read(path);

            Assert.True(read.Success);
            Assert.True(read.Missing);
            Assert.NotNull(read.State);
            Assert.Empty(read.Items);
            Assert.Null(read.Error);
        }

        [Fact]
        public void Read_ValidEmptyItems_IsNotMissing()
        {
            var path = Path.Combine(_dir, "download-state.json");
            File.WriteAllText(path, "{\"Items\":[]}");

            var read = DownloadStateIO.Read(path);

            Assert.True(read.Success);
            Assert.False(read.Missing);
            Assert.Empty(read.Items);
        }

        [Fact]
        public async Task Read_TransientInvalidFile_RecoversOnRetry()
        {
            var path = Path.Combine(_dir, "download-state.json");
            File.WriteAllText(path, "{ not json yet");

            // Another instance is in the middle of replacing the file: the
            // invalid contents become valid within the retry window.
            var writer = Task.Run(() =>
            {
                Thread.Sleep(70);
                File.WriteAllText(
                    path,
                    "{\"Items\":[{\"GameId\":7,\"GameName\":\"Game\",\"Status\":7}]}");
            });

            var read = DownloadStateIO.Read(path);
            await writer;

            Assert.True(read.Success);
            Assert.False(read.Missing);
            Assert.Single(read.Items);
            Assert.Equal(7, read.Items[0].GameId);
        }

        [Fact]
        public void Read_PersistentlyUnreadable_FailsAndIsNotTreatedAsEmpty()
        {
            var path = Path.Combine(_dir, "download-state.json");
            File.WriteAllText(path, "{ definitely not json");

            var read = DownloadStateIO.Read(path);

            Assert.False(read.Success);
            Assert.False(read.Missing);
            Assert.False(string.IsNullOrWhiteSpace(read.Error));
            Assert.Null(DownloadStateIO.ReadOrNull(path));
        }

        [Fact]
        public void ReadOrNull_NullWhenMissing_ButReturnsEmptyStateWhenRequested()
        {
            var path = Path.Combine(_dir, "download-state.json");

            Assert.Null(DownloadStateIO.ReadOrNull(path));
            Assert.NotNull(DownloadStateIO.ReadOrNull(path, nullWhenMissing: false));
        }

        [Fact]
        public void Read_NullJsonLiteral_IsFailure()
        {
            var path = Path.Combine(_dir, "download-state.json");
            File.WriteAllText(path, "null");

            var read = DownloadStateIO.Read(path);

            Assert.False(read.Success);
        }
    }
}
