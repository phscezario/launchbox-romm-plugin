using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class PlatformXmlRepairTests : IDisposable
    {
        private readonly string _root;
        private readonly string _platformsDir;
        private readonly string _backupDir;

        public PlatformXmlRepairTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "xmlrepair_" + Guid.NewGuid().ToString("N"));
            _platformsDir = Path.Combine(_root, "Data", "Platforms");
            _backupDir = Path.Combine(_root, "Data", "Backups");
            Directory.CreateDirectory(_platformsDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        private string WritePlatformXml(string fileName, params (string Guid, int GameId, string Title, string AppPath, string Installed)[] games)
        {
            var path = Path.Combine(_platformsDir, fileName);
            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement("LaunchBox",
                    games.Select(g =>
                        new XElement("Game",
                            new XElement("Title", g.Title),
                            new XElement("ApplicationPath", g.AppPath),
                            new XElement("Installed", g.Installed),
                            new XElement("ID", g.Guid))),
                    games.Select(g =>
                        new XElement("CustomField",
                            new XElement("GameID", g.Guid),
                            new XElement("Name", GameCustomFields.GameId),
                            new XElement("Value", g.GameId.ToString())))));
            doc.Save(path, SaveOptions.DisableFormatting);
            return path;
        }

        private static XElement GameById(XDocument doc, string guid)
        {
            return doc.Descendants("Game").Single(g => g.Element("ID")?.Value == guid);
        }

        [Fact]
        public void UpdateGames_RewritesApplicationPathAndInstalled_WithBackupAndUnicodePreserved()
        {
            var guid1 = Guid.NewGuid().ToString();
            var guid2 = Guid.NewGuid().ToString();
            var xmlPath = WritePlatformXml(
                "RomM _ PS1.xml",
                (guid1, 10, "Ação Jogo", @"C:\old\game.chd", "false"),
                (guid2, 20, "Other", @"C:\other\other.zip", "false"));

            var updates = new Dictionary<int, PlatformXmlGameUpdate>
            {
                [10] = new PlatformXmlGameUpdate
                {
                    UpdateApplicationPath = true,
                    ApplicationPath = @"C:\new\game.chd",
                    Installed = true,
                },
            };

            var changed = PlatformXmlRepair.UpdateGames(
                _platformsDir, _backupDir, "20260101_120000", updates);

            Assert.Equal(1, changed);
            var doc = XDocument.Load(xmlPath);
            Assert.Equal(@"C:\new\game.chd", GameById(doc, guid1).Element("ApplicationPath")?.Value);
            Assert.Equal("true", GameById(doc, guid1).Element("Installed")?.Value);
            // Other game untouched.
            Assert.Equal(@"C:\other\other.zip", GameById(doc, guid2).Element("ApplicationPath")?.Value);
            Assert.Equal("false", GameById(doc, guid2).Element("Installed")?.Value);

            // XML declaration/encoding and Unicode text are preserved; no temp files remain.
            var text = File.ReadAllText(xmlPath, Encoding.UTF8);
            Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", text);
            Assert.Contains("Ação Jogo", text);
            Assert.Empty(Directory.GetFiles(_platformsDir, "*.tmp"));
            Assert.True(File.Exists(Path.Combine(_backupDir, "RomM _ PS1_20260101_120000.xml")));
        }

        [Fact]
        public void UpdateGames_ClearsApplicationPathAndInstalled_WhenDesired()
        {
            var guid = Guid.NewGuid().ToString();
            var xmlPath = WritePlatformXml(
                "RomM _ PS2.xml",
                (guid, 11, "Game", @"C:\old\game.iso", "true"));

            var changed = PlatformXmlRepair.UpdateGames(
                _platformsDir,
                _backupDir,
                "stamp",
                new Dictionary<int, PlatformXmlGameUpdate>
                {
                    [11] = new PlatformXmlGameUpdate
                    {
                        UpdateApplicationPath = true,
                        ApplicationPath = "",
                        Installed = false,
                    },
                });

            Assert.Equal(1, changed);
            var doc = XDocument.Load(xmlPath);
            Assert.Equal("", GameById(doc, guid).Element("ApplicationPath")?.Value);
            Assert.Equal("false", GameById(doc, guid).Element("Installed")?.Value);
        }

        [Fact]
        public void UpdateGames_IsIdempotent_AndSkipsUnreadableXml()
        {
            var guid = Guid.NewGuid().ToString();
            var xmlPath = WritePlatformXml(
                "RomM _ NES.xml",
                (guid, 30, "Game", @"C:\old\game.nes", "true"));
            File.WriteAllText(Path.Combine(_platformsDir, "Broken.xml"), "<LaunchBox><Game>");

            var updates = new Dictionary<int, PlatformXmlGameUpdate>
            {
                [30] = new PlatformXmlGameUpdate
                {
                    UpdateApplicationPath = true,
                    ApplicationPath = @"C:\new\game.nes",
                    Installed = true,
                },
            };

            Assert.Equal(1, PlatformXmlRepair.UpdateGames(_platformsDir, _backupDir, "t1", updates));
            var afterFirst = File.ReadAllText(xmlPath);

            // Second pass needs no changes, so no file is rewritten or re-backed up.
            var logs = new List<string>();
            Assert.Equal(0, PlatformXmlRepair.UpdateGames(
                _platformsDir, _backupDir, "t2", updates, logs.Add));
            Assert.Equal(afterFirst, File.ReadAllText(xmlPath));
            Assert.False(File.Exists(Path.Combine(_backupDir, "RomM _ NES_t2.xml")));
            Assert.Contains(logs, l => l.Contains("Broken.xml"));
        }

        [Fact]
        public void UpdateGames_NoUpdatesOrMissingDir_ReturnsZero()
        {
            Assert.Equal(0, PlatformXmlRepair.UpdateGames(
                Path.Combine(_root, "missing"), _backupDir, "t",
                new Dictionary<int, PlatformXmlGameUpdate> { [1] = new PlatformXmlGameUpdate { Installed = true } }));
            Assert.Equal(0, PlatformXmlRepair.UpdateGames(
                _platformsDir, _backupDir, "t", new Dictionary<int, PlatformXmlGameUpdate>()));
        }
    }
}
