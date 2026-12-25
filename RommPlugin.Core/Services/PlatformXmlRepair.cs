using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;
using RommPlugin.Core.Models.Statics;

namespace RommPlugin.Core.Services
{
    /// <summary>
    /// Desired LaunchBox-side state for one RomM game inside a platform XML.
    /// </summary>
    public sealed class PlatformXmlGameUpdate
    {
        /// <summary>ApplicationPath to publish when <see cref="UpdateApplicationPath"/> is true.</summary>
        public string ApplicationPath { get; set; }

        /// <summary>Whether <see cref="ApplicationPath"/> should be rewritten.</summary>
        public bool UpdateApplicationPath { get; set; }

        /// <summary>When set, rewrites the game's &lt;Installed&gt; flag.</summary>
        public bool? Installed { get; set; }
    }

    /// <summary>
    /// Writes LaunchBox-side installation fields (ApplicationPath / Installed)
    /// directly into the platform XMLs, atomically and with backups. Used by
    /// startup/Verify/Fix repair so the persisted XML is correct even if an
    /// in-memory LaunchBox save cannot run.
    /// </summary>
    public static class PlatformXmlRepair
    {
        /// <summary>
        /// Updates every matching game in every platform XML under
        /// <paramref name="platformsDir"/>. Returns the number of XML files
        /// rewritten. Never throws for an individual unreadable XML.
        /// </summary>
        public static int UpdateGames(
            string platformsDir,
            string backupDir,
            string timestamp,
            IDictionary<int, PlatformXmlGameUpdate> updates,
            Action<string> log = null)
        {
            log = log ?? (_ => { });
            if (string.IsNullOrWhiteSpace(platformsDir)
                || !Directory.Exists(platformsDir)
                || updates == null
                || updates.Count == 0)
                return 0;

            var changedFiles = 0;
            foreach (var xmlPath in Directory.EnumerateFiles(platformsDir, "*.xml"))
            {
                XDocument doc;
                try
                {
                    doc = XDocument.Load(xmlPath, LoadOptions.PreserveWhitespace);
                }
                catch (Exception ex)
                {
                    log($"Skipping unreadable XML '{Path.GetFileName(xmlPath)}': {ex.Message}");
                    continue;
                }

                // Custom fields live as sibling blocks keyed by GameID GUID.
                var gameIdByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var element in doc.Descendants("CustomField"))
                {
                    var name = element.Element("Name")?.Value;
                    if (!string.Equals(name, GameCustomFields.GameId, StringComparison.Ordinal))
                        continue;
                    var guid = element.Element("GameID")?.Value;
                    var value = element.Element("Value")?.Value;
                    if (!string.IsNullOrWhiteSpace(guid) && int.TryParse(value, out var id))
                        gameIdByGuid[guid] = id;
                }

                if (gameIdByGuid.Count == 0)
                    continue;

                var changed = false;
                foreach (var game in doc.Descendants("Game"))
                {
                    var guid = (game.Element("ID") ?? game.Element("GameID"))?.Value;
                    if (string.IsNullOrWhiteSpace(guid)
                        || !gameIdByGuid.TryGetValue(guid, out var gameId)
                        || !updates.TryGetValue(gameId, out var update)
                        || update == null)
                        continue;

                    if (update.UpdateApplicationPath)
                    {
                        var desiredPath = update.ApplicationPath ?? "";
                        var appPathElement = game.Element("ApplicationPath");
                        var current = appPathElement?.Value ?? "";
                        if (!string.Equals(current, desiredPath, StringComparison.Ordinal))
                        {
                            if (appPathElement == null)
                                game.Add(new XElement("ApplicationPath", desiredPath));
                            else
                                appPathElement.Value = desiredPath;
                            changed = true;
                            log($"Game {gameId}: updated LaunchBox ApplicationPath -> '{desiredPath}' in '{Path.GetFileName(xmlPath)}'");
                        }
                    }

                    if (update.Installed.HasValue)
                    {
                        var desiredFlag = update.Installed.Value ? "true" : "false";
                        var installedElement = game.Element("Installed");
                        var current = installedElement?.Value ?? "";
                        if (!string.Equals(current, desiredFlag, StringComparison.OrdinalIgnoreCase))
                        {
                            if (installedElement == null)
                                game.Add(new XElement("Installed", desiredFlag));
                            else
                                installedElement.Value = desiredFlag;
                            changed = true;
                            log($"Game {gameId}: updated LaunchBox Installed -> {desiredFlag} in '{Path.GetFileName(xmlPath)}'");
                        }
                    }
                }

                if (!changed)
                    continue;

                if (!string.IsNullOrWhiteSpace(backupDir))
                {
                    try
                    {
                        Directory.CreateDirectory(backupDir);
                        var backupName = Path.GetFileNameWithoutExtension(xmlPath) + "_" + timestamp + ".xml";
                        File.Copy(xmlPath, Path.Combine(backupDir, backupName), true);
                    }
                    catch (Exception ex)
                    {
                        log($"Backup warning for '{Path.GetFileName(xmlPath)}': {ex.Message}");
                    }
                }

                try
                {
                    SaveXmlAtomically(doc, xmlPath);
                    changedFiles++;
                }
                catch (Exception ex)
                {
                    log($"Could not save XML '{Path.GetFileName(xmlPath)}': {ex.Message}");
                    RommLogger.LogError($"[WrapperRepair] Could not save XML '{xmlPath}': {ex.Message}");
                }
            }

            return changedFiles;
        }

        /// <summary>
        /// Saves the document to a sibling temp file and replaces the target,
        /// preserving UTF-8 (no BOM), the XML declaration and content encoding.
        /// </summary>
        public static void SaveXmlAtomically(XDocument doc, string xmlPath)
        {
            var dir = Path.GetDirectoryName(xmlPath) ?? ".";
            var tempPath = Path.Combine(dir, "." + Path.GetFileName(xmlPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                var settings = new XmlWriterSettings
                {
                    Encoding = new UTF8Encoding(false),
                    Indent = false,
                    CloseOutput = true
                };

                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = XmlWriter.Create(stream, settings))
                {
                    doc.Save(writer);
                }

                if (!File.Exists(xmlPath))
                {
                    File.Move(tempPath, xmlPath);
                    return;
                }

                try
                {
                    File.Replace(tempPath, xmlPath, null);
                }
                catch (IOException)
                {
                    // Volume without Replace support (or a transient lock):
                    // fall back to the previous overwrite path.
                    File.Copy(tempPath, xmlPath, overwrite: true);
                }
                catch (PlatformNotSupportedException)
                {
                    File.Copy(tempPath, xmlPath, overwrite: true);
                }
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }
}
