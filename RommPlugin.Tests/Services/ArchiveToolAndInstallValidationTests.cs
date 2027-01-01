using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Helpers;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class ArchiveToolAndInstallValidationTests : IDisposable
    {
        private readonly string _dir;

        public ArchiveToolAndInstallValidationTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "archivetool_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private static void WriteZip(string path, params (string Name, string Text)[] entries)
        {
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var entry in entries)
                {
                    var e = zip.CreateEntry(entry.Name);
                    using (var s = e.Open())
                    {
                        var bytes = Encoding.UTF8.GetBytes(entry.Text);
                        s.Write(bytes, 0, bytes.Length);
                    }
                }
            }
        }

        [Fact]
        public void ValidateLaunchboxConfig_PassesWhenDefaultExecutableIsPresent()
        {
            var zip = Path.Combine(_dir, "folder.zip");
            WriteZip(zip,
                ("game/_launchbox.json", "{\"DefaultFileName\":\"run.exe\"}"),
                ("game/run.exe", "exe"));

            var probe = ArchiveTool.Probe(zip);

            Assert.True(probe.IsArchive);
            Assert.True(probe.HasLaunchboxConfig);
            ArchiveTool.ValidateLaunchboxConfig(zip, probe);
        }

        [Fact]
        public void DefaultArchiveTimeouts_AreInfinite()
        {
            // Archive listing, entry reads and extraction must not abort on a
            // short timeout: slow/weak PCs may need a long time. If truly hung,
            // restarting LaunchBox is acceptable.
            var timeoutFields = typeof(ArchiveTool)
                .GetFields(BindingFlags.NonPublic | BindingFlags.Static)
                .Where(f => f.Name.StartsWith("Default", StringComparison.Ordinal) &&
                            f.Name.EndsWith("Timeout", StringComparison.Ordinal))
                .ToList();

            Assert.NotEmpty(timeoutFields);
            foreach (var field in timeoutFields)
            {
                var timeout = (TimeSpan)field.GetValue(null);
                Assert.True(
                    timeout == Timeout.InfiniteTimeSpan || timeout == TimeSpan.MaxValue,
                    $"{field.Name} must wait indefinitely, but was {timeout}");
            }
        }

        [Fact]
        public void ValidateLaunchboxConfig_ThrowsNamingMissingExecutable()
        {
            var zip = Path.Combine(_dir, "incomplete.zip");
            WriteZip(zip,
                ("game/_launchbox.json", "{\"DefaultFileName\":\"missing.exe\"}"),
                ("game/data.pak", "data"));

            var probe = ArchiveTool.Probe(zip);

            Assert.True(probe.IsArchive);
            Assert.True(probe.HasLaunchboxConfig);

            var ex = Assert.Throws<ArchiveIncompleteException>(
                () => ArchiveTool.ValidateLaunchboxConfig(zip, probe));

            Assert.Equal("missing.exe", ex.MissingExecutable);
            Assert.Contains("missing.exe", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ValidateLaunchboxConfig_SkipsWhenConfigEntryCannotBeRead()
        {
            // A read timeout/local I/O failure is not a server-side verdict:
            // validation is a fail-fast optimization, never a reason to block.
            var probe = new ArchiveProbe
            {
                Path = Path.Combine(_dir, "missing.zip"),
                IsArchive = true,
                HasLaunchboxConfig = true,
                EntryNames = new List<string> { "game/_launchbox.json" }
            };

            ArchiveTool.ValidateLaunchboxConfig(probe.Path, probe);
        }

        [Fact]
        public void TryExtractGameFolder_ReportsMissingConfigAfterExtraction()
        {
            var zip = Path.Combine(_dir, "nocfg.zip");
            WriteZip(zip, ("game/data.bin", "data"));
            var dest = Path.Combine(_dir, "NoCfg");

            var ok = ArchiveTool.TryExtractGameFolder(zip, dest, out var error);

            Assert.False(ok);
            Assert.Contains("not found after extracting", error, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(dest));
        }

        [Fact]
        public void ValidateLaunchboxConfig_ThrowsWhenConfigEntryIsCorrupt()
        {
            var zip = Path.Combine(_dir, "badconfig.zip");
            WriteZip(zip,
                ("_launchbox.json", "{ broken"),
                ("game.exe", "exe"));

            var probe = ArchiveTool.Probe(zip);

            Assert.True(probe.HasLaunchboxConfig);
            Assert.Throws<ArchiveIncompleteException>(
                () => ArchiveTool.ValidateLaunchboxConfig(zip, probe));
        }

        [Fact]
        public void NormalizeLegacyWrapper_UnwrapsEnvelopeAndIgnoresOrdinaryZip()
        {
            var innerZipPath = Path.Combine(_dir, "inner.zip");
            WriteZip(innerZipPath, ("content.bin", "real"));
            var innerBytes = File.ReadAllBytes(innerZipPath);

            var envelope = Path.Combine(_dir, "acedrive.zip");
            using (var fs = new FileStream(envelope, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var e = zip.CreateEntry("roms/ArcadeClassics/acedrive.zip");
                using (var s = e.Open())
                    s.Write(innerBytes, 0, innerBytes.Length);
            }

            var result = ArchiveTool.NormalizeLegacyWrapper(envelope, "acedrive.zip");

            Assert.True(result.IsWrapper);
            Assert.True(result.Success, result.Error);
            Assert.Equal(envelope, result.FinalPath);

            var ordinary = Path.Combine(_dir, "ordinary.zip");
            WriteZip(ordinary, ("content.bin", "plain"));
            var ordinaryBytes = File.ReadAllBytes(ordinary);

            var untouched = ArchiveTool.NormalizeLegacyWrapper(ordinary, "ordinary.zip");

            Assert.False(untouched.IsWrapper);
            Assert.Equal(ordinaryBytes, File.ReadAllBytes(ordinary));
        }

        [Fact]
        public void IsFileInstallValid_RejectsLegacyWrapperAndAcceptsRealZip()
        {
            var envelope = Path.Combine(_dir, "wrapper.zip");
            WriteZip(envelope, ("roms/PS1/game.bin", "data"));

            var real = Path.Combine(_dir, "real.zip");
            WriteZip(real, ("content.bin", "data"));

            Assert.False(InstallValidation.IsFileInstallValid(envelope));
            Assert.True(InstallValidation.IsLegacyWrapperArchive(envelope));
            Assert.True(InstallValidation.IsFileInstallValid(real));
            Assert.False(InstallValidation.IsLegacyWrapperArchive(real));
        }

        [Fact]
        public void ResolveInstalledPath_WrapperWithPublishedInner_PointsAtInnerFile()
        {
            var roms = Path.Combine(_dir, "Roms");
            var platformDir = Path.Combine(roms, RommConstants.RomsSubfolder, "PS1");
            Directory.CreateDirectory(platformDir);

            var wrapper = Path.Combine(platformDir, "game.chd.zip");
            WriteZip(wrapper, ("roms/PS1/game.chd", "data"));
            var inner = Path.Combine(platformDir, "game.chd");
            File.WriteAllText(inner, "data");

            var resolved = InstallValidation.ResolveInstalledPath(roms, "PS1", "game.chd", false);

            Assert.Equal(inner, resolved);
        }

        [Fact]
        public void ResolveFolderApplicationPath_UsesConfigDefaultOrFolder()
        {
            var folder = Path.Combine(_dir, "MyGame");
            Directory.CreateDirectory(folder);
            Assert.Equal(Path.GetFullPath(folder), InstallValidation.ResolveFolderApplicationPath(folder));

            File.WriteAllText(
                Path.Combine(folder, RommConstants.LaunchboxConfigFile),
                "{\"DefaultFileName\":\"bin\\\\Game.exe\"}");
            Assert.Equal(
                Path.GetFullPath(Path.Combine(folder, "bin\\Game.exe")),
                InstallValidation.ResolveFolderApplicationPath(folder));

            File.WriteAllText(
                Path.Combine(folder, RommConstants.LaunchboxConfigFile),
                "{ broken");
            Assert.Equal(Path.GetFullPath(folder), InstallValidation.ResolveFolderApplicationPath(folder));
        }

        [Fact]
        public void IsInstalledPathValid_RejectsWrapperZipForFileLayouts()
        {
            var envelope = Path.Combine(_dir, "wrapper2.zip");
            WriteZip(envelope, ("roms/PS1/game.bin", "data"));

            Assert.False(InstallValidation.IsInstalledPathValid(envelope, GameLayout.RomArchive));
            Assert.False(InstallValidation.IsInstalledPathValid(envelope, GameLayout.RomFile));
        }
    }
}
