using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using RommPlugin.Core.Helpers;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class WrapperArchiveRepairTests : IDisposable
    {
        private readonly string _dir;

        public WrapperArchiveRepairTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "wrapperrepair_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private string TempFile(string name) => Path.Combine(_dir, name);

        private static void WriteZip(string path, params (string Name, byte[] Bytes)[] entries)
        {
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var entry in entries)
                {
                    var e = zip.CreateEntry(entry.Name);
                    using (var s = e.Open())
                        s.Write(entry.Bytes, 0, entry.Bytes.Length);
                }
            }
        }

        private static byte[] CreateZipBytes(params (string Name, byte[] Bytes)[] entries)
        {
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var entry in entries)
                    {
                        var e = zip.CreateEntry(entry.Name);
                        using (var s = e.Open())
                            s.Write(entry.Bytes, 0, entry.Bytes.Length);
                    }
                }
                return ms.ToArray();
            }
        }

        private static byte[] Bytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);

        private string[] StagingDirs() =>
            Directory.GetDirectories(_dir, ".romm_unwrap_*");

        [Fact]
        public void Inspect_ZipInZipWrapper_IsRecognized()
        {
            var innerZip = CreateZipBytes(("content.bin", Bytes("real rom")));
            var outer = TempFile("acedrive.zip");
            WriteZip(outer, ("roms/ArcadeClassics/acedrive.zip", innerZip));

            var info = WrapperArchiveRepair.Inspect(outer, "acedrive.zip");

            Assert.True(info.IsWrapper);
            Assert.Equal("roms/ArcadeClassics/acedrive.zip", info.EntryPath);
            Assert.Equal("acedrive.zip", info.InnerFileName);
            Assert.Equal(innerZip.Length, info.EntryLength);
        }

        [Fact]
        public void Unwrap_ZipInZip_ReplacesWrapperWithInnerZipAtSamePath()
        {
            var innerZip = CreateZipBytes(("content.bin", Bytes("real rom")));
            var outer = TempFile("acedrive.zip");
            WriteZip(outer, ("roms/ArcadeClassics/acedrive.zip", innerZip));

            var result = WrapperArchiveRepair.Unwrap(outer, "acedrive.zip");

            Assert.True(result.IsWrapper);
            Assert.True(result.Success, result.Error);
            Assert.Equal(outer, result.FinalPath);
            Assert.True(File.Exists(outer));

            using (var archive = ZipFile.OpenRead(outer))
            {
                var entry = Assert.Single(archive.Entries);
                Assert.Equal("content.bin", entry.FullName);
            }

            Assert.Empty(StagingDirs());
        }

        [Fact]
        public void Unwrap_RawFileInsideWrapper_PublishesRenamedFileAndDeletesWrapper()
        {
            var outer = TempFile("Barbie - Race & Ride (USA).chd.zip");
            WriteZip(outer, ("roms/PS1/Barbie - Race & Ride (USA).chd", Bytes("chd-data")));

            var result = WrapperArchiveRepair.Unwrap(outer, "Barbie - Race & Ride (USA).chd");

            Assert.True(result.Success, result.Error);
            var expected = Path.Combine(_dir, "Barbie - Race & Ride (USA).chd");
            Assert.Equal(expected, result.FinalPath);
            Assert.True(File.Exists(expected));
            Assert.Equal("chd-data", File.ReadAllText(expected));
            Assert.False(File.Exists(outer));
            Assert.Empty(StagingDirs());
        }

        [Fact]
        public void Inspect_MultipleEntries_IsNotAWrapper()
        {
            var path = TempFile("multi.zip");
            WriteZip(path,
                ("roms/PS1/game.bin", Bytes("a")),
                ("roms/PS1/other.bin", Bytes("b")));

            var info = WrapperArchiveRepair.Inspect(path, "game.bin");

            Assert.False(info.IsWrapper);
            Assert.Contains("multiple", info.Error, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Inspect_SingleEntryOutsideRoms_IsNotAWrapper()
        {
            var path = TempFile("plain.zip");
            WriteZip(path, ("game.bin", Bytes("a")));

            Assert.False(WrapperArchiveRepair.Inspect(path, "game.bin").IsWrapper);
        }

        [Fact]
        public void Inspect_NonZip_IsNotAWrapperAndDoesNotThrow()
        {
            var path = TempFile("game.chd");
            File.WriteAllText(path, "not a zip");

            var info = WrapperArchiveRepair.Inspect(path, "game.chd");

            Assert.False(info.IsWrapper);
            Assert.False(string.IsNullOrWhiteSpace(info.Error));
        }

        [Fact]
        public void Inspect_ExpectedNameMismatch_IsNotAWrapper()
        {
            var path = TempFile("wrap.zip");
            WriteZip(path, ("roms/PS1/other.bin", Bytes("a")));

            var info = WrapperArchiveRepair.Inspect(path, "game.bin");

            Assert.False(info.IsWrapper);
            Assert.Contains("does not match", info.Error, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Inspect_IgnoresDirectoryEntriesAroundTheSingleFile()
        {
            var path = TempFile("withdirs.zip");
            WriteZip(path,
                ("roms/", new byte[0]),
                ("roms/PS1/", new byte[0]),
                ("roms/PS1/game.bin", Bytes("a")));

            Assert.True(WrapperArchiveRepair.Inspect(path, "game.bin").IsWrapper);
        }

        [Fact]
        public void Unwrap_TargetAlreadyExists_FailsWithoutTouchingEitherFile()
        {
            var path = TempFile("raw.zip");
            WriteZip(path, ("roms/PS1/raw.bin", Bytes("new")));
            var existing = TempFile("raw.bin");
            File.WriteAllText(existing, "keep");
            var wrapperBytes = File.ReadAllBytes(path);

            var result = WrapperArchiveRepair.Unwrap(path, "raw.bin");

            Assert.True(result.IsWrapper);
            Assert.False(result.Success);
            Assert.Contains("already exists", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("keep", File.ReadAllText(existing));
            Assert.Equal(wrapperBytes, File.ReadAllBytes(path));
            Assert.Empty(StagingDirs());
        }

        [Fact]
        public void Unwrap_EmptyEntry_FailsWithoutDeletingWrapper()
        {
            var path = TempFile("empty.zip");
            WriteZip(path, ("roms/PS1/empty.bin", new byte[0]));

            var result = WrapperArchiveRepair.Unwrap(path, "empty.bin");

            Assert.True(result.IsWrapper);
            Assert.False(result.Success);
            Assert.True(File.Exists(path));
            Assert.Empty(StagingDirs());
        }
    }
}
