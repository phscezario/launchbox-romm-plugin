using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Newtonsoft.Json;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class LegacyWrapperRepairRunnerTests : IDisposable
    {
        private readonly string _root;
        private readonly string _launchBoxDir;
        private readonly string _pluginDir;
        private readonly string _platformsDir;
        private readonly string _romsDir;

        public LegacyWrapperRepairRunnerTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "wrapperrunner_" + Guid.NewGuid().ToString("N"));
            _launchBoxDir = Path.Combine(_root, "LaunchBox");
            _pluginDir = Path.Combine(_launchBoxDir, "Plugins", "RommTest");
            _platformsDir = Path.Combine(_launchBoxDir, "Data", "Platforms");
            _romsDir = Path.Combine(_root, "Roms", "romm", "roms", "PS1");
            Directory.CreateDirectory(_pluginDir);
            Directory.CreateDirectory(_platformsDir);
            Directory.CreateDirectory(_romsDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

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

        private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

        private void WritePlatformXml(params (string Guid, int GameId, string AppPath)[] games)
        {
            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement("LaunchBox",
                    games.Select(g =>
                        new XElement("Game",
                            new XElement("Title", "Ação – Jogo"),
                            new XElement("ApplicationPath", g.AppPath),
                            new XElement("ID", g.Guid))),
                    games.Select(g =>
                        new XElement("CustomField",
                            new XElement("GameID", g.Guid),
                            new XElement("Name", GameCustomFields.GameId),
                            new XElement("Value", g.GameId.ToString())))));

            doc.Save(Path.Combine(_platformsDir, "RomM _ PS1.xml"), SaveOptions.DisableFormatting);
        }

        private static string ReadAppPath(string xmlPath, string guid)
        {
            var doc = XDocument.Load(xmlPath);
            return doc.Descendants("Game")
                .Single(g => g.Element("ID")?.Value == guid)
                .Element("ApplicationPath")?.Value;
        }

        private InstalledGamesFile BuildCase(string rawPath, string zipPath, string folderPath)
        {
            var rawWrapper = Path.Combine(_romsDir, "game.chd.zip");
            WriteZip(rawWrapper, ("roms/PS1/game.chd", Bytes("chd-content")));

            var innerZip = CreateZipBytes(("content.bin", Bytes("real zip")));
            var zipWrapper = Path.Combine(_romsDir, "acedrive.zip");
            WriteZip(zipWrapper, ("roms/PS1/acedrive.zip", innerZip));

            var realZip = Path.Combine(_romsDir, "ordinary.zip");
            WriteZip(realZip, ("content.bin", Bytes("ordinary")));

            var folder = Path.Combine(_romsDir, "FolderGame");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, RommConstants.LaunchboxConfigFile), "{\"DefaultFileName\":\"run.exe\"}");
            File.WriteAllText(Path.Combine(folder, "run.exe"), "exe");

            var guid42 = Guid.NewGuid().ToString();
            var guid43 = Guid.NewGuid().ToString();
            var guid44 = Guid.NewGuid().ToString();
            var guid45 = Guid.NewGuid().ToString();
            WritePlatformXml(
                (guid42, 42, rawWrapper),
                (guid43, 43, zipWrapper),
                (guid44, 44, realZip),
                (guid45, 45, folder));

            var records = new List<InstalledGameRecord>
            {
                new InstalledGameRecord
                {
                    RommGameId = 42, Title = "Raw Game", Platform = "RomM | PS1", FileName = "game.chd",
                    InstalledPath = rawWrapper, Layout = "RomArchive", InstalledAt = DateTime.UtcNow
                },
                new InstalledGameRecord
                {
                    RommGameId = 43, Title = "Zip Game", Platform = "RomM | PS1", FileName = "acedrive.zip",
                    InstalledPath = zipWrapper, Layout = "RomArchive", InstalledAt = DateTime.UtcNow
                },
                new InstalledGameRecord
                {
                    RommGameId = 44, Title = "Real Zip", Platform = "RomM | PS1", FileName = "ordinary.zip",
                    InstalledPath = realZip, Layout = "RomArchive", InstalledAt = DateTime.UtcNow
                },
                new InstalledGameRecord
                {
                    RommGameId = 45, Title = "Folder Game", Platform = "RomM | PS1", FileName = "FolderGame",
                    InstalledPath = folder, Layout = "", InstalledAt = DateTime.UtcNow
                },
                new InstalledGameRecord
                {
                    RommGameId = 46, Title = "Uninstalled", Platform = "RomM | PS1", FileName = "old.zip",
                    InstalledPath = Path.Combine(_romsDir, "old.zip"), Layout = "RomArchive",
                    UninstalledAt = DateTime.UtcNow
                }
            };

            var state = new DownloadState
            {
                Items = new List<DownloadItem>
                {
                    new DownloadItem
                    {
                        GameId = 42, GameName = "Raw Game", Status = DownloadStatus.Installed,
                        FilePath = rawWrapper, InstalledPath = rawWrapper, Layout = "RomArchive"
                    },
                    new DownloadItem
                    {
                        GameId = 43, GameName = "Zip Game", Status = DownloadStatus.Installed,
                        FilePath = zipWrapper, InstalledPath = zipWrapper, Layout = "RomArchive"
                    },
                    new DownloadItem
                    {
                        GameId = 44, GameName = "Real Zip", Status = DownloadStatus.Installed,
                        FilePath = realZip, InstalledPath = realZip, Layout = "RomArchive"
                    }
                }
            };

            var file = new InstalledGamesFile { Games = records };
            File.WriteAllText(Path.Combine(_pluginDir, RommConstants.InstalledGamesFile), JsonConvert.SerializeObject(file, Formatting.Indented));
            File.WriteAllText(Path.Combine(_pluginDir, RommConstants.DownloadStateFile), JsonConvert.SerializeObject(state, Formatting.Indented));
            return file;
        }

        [Fact]
        public void RepairAll_DryRun_DoesNotChangeRecordsOrFiles()
        {
            var xmlPath = Path.Combine(_platformsDir, "RomM _ PS1.xml");
            var file = BuildCase(null, null, null);
            var installedBefore = File.ReadAllText(Path.Combine(_pluginDir, RommConstants.InstalledGamesFile));
            var stateBefore = File.ReadAllText(Path.Combine(_pluginDir, RommConstants.DownloadStateFile));
            var xmlBefore = File.ReadAllText(xmlPath);
            var rawWrapper = Path.Combine(_romsDir, "game.chd.zip");

            var summary = LegacyWrapperRepairRunner.RepairAll(file, dryRun: true, log: null, pluginFolder: _pluginDir);

            Assert.True(summary.DryRun);
            Assert.True(summary.WrappersFound >= 3);
            Assert.Equal(0, summary.Repaired);
            Assert.Equal(rawWrapper, file.Games.Single(g => g.RommGameId == 42).InstalledPath);
            Assert.Equal(installedBefore, File.ReadAllText(Path.Combine(_pluginDir, RommConstants.InstalledGamesFile)));
            Assert.Equal(stateBefore, File.ReadAllText(Path.Combine(_pluginDir, RommConstants.DownloadStateFile)));
            Assert.Equal(xmlBefore, File.ReadAllText(xmlPath));
            Assert.True(File.Exists(rawWrapper));
            Assert.False(Directory.Exists(Path.Combine(_launchBoxDir, "Data", RommConstants.BackupFolderName)));
        }

        [Fact]
        public void RepairAll_RepairsWrappersAndReconcilesRecordsStateAndXml_WithBackups()
        {
            var xmlPath = Path.Combine(_platformsDir, "RomM _ PS1.xml");
            var file = BuildCase(null, null, null);
            var rawWrapper = Path.Combine(_romsDir, "game.chd.zip");
            var rawFinal = Path.Combine(_romsDir, "game.chd");
            var zipFinal = Path.Combine(_romsDir, "acedrive.zip");
            var realZip = Path.Combine(_romsDir, "ordinary.zip");
            var folder = Path.Combine(_romsDir, "FolderGame");
            var xmlDoc = XDocument.Load(xmlPath);
            var guid42 = xmlDoc.Descendants("CustomField")
                .Where(c => c.Element("Name")?.Value == GameCustomFields.GameId && c.Element("Value")?.Value == "42")
                .Select(c => c.Element("GameID")?.Value).Single();
            var guid43 = xmlDoc.Descendants("CustomField")
                .Where(c => c.Element("Name")?.Value == GameCustomFields.GameId && c.Element("Value")?.Value == "43")
                .Select(c => c.Element("GameID")?.Value).Single();
            var guid44 = xmlDoc.Descendants("CustomField")
                .Where(c => c.Element("Name")?.Value == GameCustomFields.GameId && c.Element("Value")?.Value == "44")
                .Select(c => c.Element("GameID")?.Value).Single();
            var guid45 = xmlDoc.Descendants("CustomField")
                .Where(c => c.Element("Name")?.Value == GameCustomFields.GameId && c.Element("Value")?.Value == "45")
                .Select(c => c.Element("GameID")?.Value).Single();

            var notified = new Dictionary<int, string>();
            var summary = LegacyWrapperRepairRunner.RepairAll(
                file,
                dryRun: false,
                log: null,
                pluginFolder: _pluginDir,
                onApplicationPathChanged: (id, path) => notified[id] = path);

            Assert.Equal(3, summary.Repaired);
            Assert.Equal(0, summary.Failed);
            Assert.Equal(rawFinal, notified[42]);
            Assert.Equal(zipFinal, notified[43]);
            Assert.False(notified.ContainsKey(44));

            // XML keeps its UTF-8 declaration/Unicode text and leaves no temp files.
            var xmlText = File.ReadAllText(xmlPath, Encoding.UTF8);
            Assert.Contains("Ação – Jogo", xmlText);
            Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", xmlText);
            Assert.Empty(Directory.GetFiles(_platformsDir, "*.tmp"));

            // 20 raw files: deleted wrapper + renamed real file.
            var rawRecord = file.Games.Single(g => g.RommGameId == 42);
            Assert.Equal(rawFinal, rawRecord.InstalledPath);
            Assert.Equal("RomFile", rawRecord.Layout);
            Assert.True(File.Exists(rawFinal));
            Assert.False(File.Exists(rawWrapper));
            Assert.Equal("chd-content", File.ReadAllText(rawFinal));

            // 50 zip-in-zip: same path, now the real inner zip.
            var zipRecord = file.Games.Single(g => g.RommGameId == 43);
            Assert.Equal(zipFinal, zipRecord.InstalledPath);
            Assert.Equal("RomArchive", zipRecord.Layout);
            using (var archive = ZipFile.OpenRead(zipFinal))
                Assert.Equal("content.bin", Assert.Single(archive.Entries).FullName);

            // Ordinary real zip untouched.
            var realRecord = file.Games.Single(g => g.RommGameId == 44);
            Assert.Equal(realZip, realRecord.InstalledPath);
            Assert.True(File.Exists(realZip));
            using (var archive = ZipFile.OpenRead(realZip))
                Assert.Equal("content.bin", Assert.Single(archive.Entries).FullName);

            // Folder install already has _launchbox.json: layout aligned and XML
            // points at the configured executable.
            var folderRecord = file.Games.Single(g => g.RommGameId == 45);
            Assert.Equal(folder, folderRecord.InstalledPath);
            Assert.Equal("FolderGame", folderRecord.Layout);

            // Uninstalled record untouched.
            Assert.True(file.Games.Single(g => g.RommGameId == 46).UninstalledAt.HasValue);

            // LaunchBox XMLs updated by matching <ID> + sibling CustomField.
            Assert.Equal(rawFinal, ReadAppPath(xmlPath, guid42));
            Assert.Equal(zipFinal, ReadAppPath(xmlPath, guid43));
            Assert.Equal(realZip, ReadAppPath(xmlPath, guid44));
            Assert.Equal(Path.Combine(folder, "run.exe"), ReadAppPath(xmlPath, guid45));

            // installed-games.json persisted.
            var persistedFile = JsonConvert.DeserializeObject<InstalledGamesFile>(
                File.ReadAllText(Path.Combine(_pluginDir, RommConstants.InstalledGamesFile)));
            Assert.Equal(rawFinal, persistedFile.Games.Single(g => g.RommGameId == 42).InstalledPath);
            Assert.Equal("RomFile", persistedFile.Games.Single(g => g.RommGameId == 42).Layout);
            Assert.Equal("FolderGame", persistedFile.Games.Single(g => g.RommGameId == 45).Layout);

            // download-state.json paths aligned (only when old path vanished).
            var persistedState = JsonConvert.DeserializeObject<DownloadState>(
                File.ReadAllText(Path.Combine(_pluginDir, RommConstants.DownloadStateFile)));
            var rawState = persistedState.Items.Single(i => i.GameId == 42);
            Assert.Equal(rawFinal, rawState.FilePath);
            Assert.Equal(rawFinal, rawState.InstalledPath);
            var zipState = persistedState.Items.Single(i => i.GameId == 43);
            Assert.Equal(zipFinal, zipState.FilePath);
            Assert.Equal("RomArchive", zipState.Layout);
            Assert.Equal(realZip, persistedState.Items.Single(i => i.GameId == 44).FilePath);

            // Timestamped backups exist outside the plug-in folder.
            var backupDir = Path.Combine(_launchBoxDir, "Data", RommConstants.BackupFolderName);
            Assert.True(Directory.Exists(backupDir));
            Assert.NotEmpty(Directory.GetFiles(backupDir, "installed-games_*.json"));
            Assert.NotEmpty(Directory.GetFiles(backupDir, "download-state_*.json"));
            Assert.NotEmpty(Directory.GetFiles(backupDir, "RomM _ PS1_*.xml"));
            Assert.Empty(Directory.GetDirectories(_romsDir, ".romm_unwrap_*"));
        }

        [Fact]
        public void RepairAll_IsIdempotent()
        {
            var file = BuildCase(null, null, null);
            LegacyWrapperRepairRunner.RepairAll(file, dryRun: false, log: null, pluginFolder: _pluginDir);

            var statePath = Path.Combine(_pluginDir, RommConstants.DownloadStateFile);
            var stateBefore = File.ReadAllText(statePath);

            var second = LegacyWrapperRepairRunner.RepairAll(file, dryRun: false, log: null, pluginFolder: _pluginDir);

            Assert.Equal(0, second.Repaired);
            Assert.Equal(0, second.Failed);
            Assert.Equal(stateBefore, File.ReadAllText(statePath));
        }

        [Fact]
        public void RepairAll_PublishesSiblingFolderWithConfigAndDeletesWrapper()
        {
            var romsPlatform = Path.Combine(_root, "Roms", "romm", "roms", "FolderPlatform");
            Directory.CreateDirectory(romsPlatform);
            var siblingFolder = Path.Combine(romsPlatform, "Drakengard 3");
            Directory.CreateDirectory(siblingFolder);
            File.WriteAllText(Path.Combine(siblingFolder, RommConstants.LaunchboxConfigFile), "{\"DefaultFileName\":\"game.exe\"}");
            var wrapper = Path.Combine(romsPlatform, "Drakengard 3.zip");
            WriteZip(wrapper, ("content.bin", Bytes("placeholder")));

            var record = new InstalledGameRecord
            {
                RommGameId = 50, Title = "Drakengard 3", Platform = "RomM | FolderPlatform",
                FileName = "Drakengard 3", InstalledPath = wrapper, Layout = "RomArchive",
                InstalledAt = DateTime.UtcNow
            };
            var file = new InstalledGamesFile { Games = new List<InstalledGameRecord> { record } };

            var notified = new Dictionary<int, string>();
            var summary = LegacyWrapperRepairRunner.RepairAll(
                file,
                dryRun: false,
                log: null,
                pluginFolder: _pluginDir,
                onApplicationPathChanged: (id, path) => notified[id] = path);

            Assert.Equal(1, summary.Repaired);
            Assert.Equal(siblingFolder, record.InstalledPath);
            Assert.Equal("FolderGame", record.Layout);
            Assert.Equal(Path.Combine(siblingFolder, "game.exe"), notified[50]);
            Assert.True(Directory.Exists(siblingFolder));
            Assert.False(File.Exists(wrapper));
        }

        [Fact]
        public void RepairAll_WithGameIds_OnlyRepairsSelectedGames()
        {
            var xmlPath = Path.Combine(_platformsDir, "RomM _ PS1.xml");
            var file = BuildCase(null, null, null);
            var rawWrapper = Path.Combine(_romsDir, "game.chd.zip");
            var rawFinal = Path.Combine(_romsDir, "game.chd");
            var zipWrapper = Path.Combine(_romsDir, "acedrive.zip");
            var realZip = Path.Combine(_romsDir, "ordinary.zip");
            var folder = Path.Combine(_romsDir, "FolderGame");

            var xmlDoc = XDocument.Load(xmlPath);
            var guid42 = xmlDoc.Descendants("CustomField")
                .Where(c => c.Element("Name")?.Value == GameCustomFields.GameId && c.Element("Value")?.Value == "42")
                .Select(c => c.Element("GameID")?.Value).Single();
            var guid43 = xmlDoc.Descendants("CustomField")
                .Where(c => c.Element("Name")?.Value == GameCustomFields.GameId && c.Element("Value")?.Value == "43")
                .Select(c => c.Element("GameID")?.Value).Single();

            var notified = new Dictionary<int, string>();
            var summary = LegacyWrapperRepairRunner.RepairAll(
                file,
                dryRun: false,
                log: null,
                pluginFolder: _pluginDir,
                onApplicationPathChanged: (id, path) => notified[id] = path,
                gameIds: new[] { 42 });

            // Only game 42 is inspected/repaired; everything else stays untouched.
            Assert.Equal(1, summary.WrappersFound);
            Assert.Equal(1, summary.Repaired);
            Assert.Equal(0, summary.Failed);
            Assert.Equal(new[] { 42 }, notified.Keys.ToArray());

            Assert.Equal(rawFinal, file.Games.Single(g => g.RommGameId == 42).InstalledPath);
            Assert.True(File.Exists(rawFinal));
            Assert.False(File.Exists(rawWrapper));

            var zipRecord = file.Games.Single(g => g.RommGameId == 43);
            Assert.Equal(zipWrapper, zipRecord.InstalledPath);
            Assert.True(File.Exists(zipWrapper));

            // Folder layout alignment (game 45) was not touched either.
            Assert.Equal("", file.Games.Single(g => g.RommGameId == 45).Layout);

            // XML only rewrote game 42's ApplicationPath.
            Assert.Equal(rawFinal, ReadAppPath(xmlPath, guid42));
            Assert.Equal(zipWrapper, ReadAppPath(xmlPath, guid43));

            // Persisted JSON only changed game 42.
            var persistedFile = JsonConvert.DeserializeObject<InstalledGamesFile>(
                File.ReadAllText(Path.Combine(_pluginDir, RommConstants.InstalledGamesFile)));
            Assert.Equal(rawFinal, persistedFile.Games.Single(g => g.RommGameId == 42).InstalledPath);
            Assert.Equal(zipWrapper, persistedFile.Games.Single(g => g.RommGameId == 43).InstalledPath);
            Assert.Equal("", persistedFile.Games.Single(g => g.RommGameId == 45).Layout);

            var persistedState = JsonConvert.DeserializeObject<DownloadState>(
                File.ReadAllText(Path.Combine(_pluginDir, RommConstants.DownloadStateFile)));
            Assert.Equal(rawFinal, persistedState.Items.Single(i => i.GameId == 42).FilePath);
            Assert.Equal(zipWrapper, persistedState.Items.Single(i => i.GameId == 43).FilePath);
            Assert.Equal(realZip, persistedState.Items.Single(i => i.GameId == 44).FilePath);
            Assert.Equal(folder, file.Games.Single(g => g.RommGameId == 45).InstalledPath);
        }
    }
}
