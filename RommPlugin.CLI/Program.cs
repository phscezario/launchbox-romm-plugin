using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using Newtonsoft.Json;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;

namespace RommPlugin.CLI
{
    class Program
    {
        private static string _logDir;
        private static Action _closeStatusForm;

        static void CloseStatusForm()
        {
            try
            {
                var close = _closeStatusForm;
                _closeStatusForm = null;
                if (close != null)
                    close();
            }
            catch
            {
            }
        }

        static void LogToFile(string message)
        {
            try
            {
                if (string.IsNullOrEmpty(_logDir))
                    _logDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
                Directory.CreateDirectory(_logDir);
                var filePath = Path.Combine(_logDir, $"cli-{DateTime.Now:yyyy-MM-dd}.log");
                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
                File.AppendAllText(filePath, line + Environment.NewLine);
            }
            catch { }
        }

        static int Main(string[] args)
        {
            if (args.Length < 1)
            {
                Console.Error.WriteLine("Usage: RommPlugin.CLI.exe <pending_hierarchy.json>");
                Console.Error.WriteLine("       RommPlugin.CLI.exe --remove-all <dataDir> [--restart <launchBoxExe>]");
                Console.Error.WriteLine("       RommPlugin.CLI.exe --apply-update <updateDir> <pluginDir> <launchBoxExe>");
                Console.Error.WriteLine("       RommPlugin.CLI.exe --reconcile-dry-run <pluginDir> <packageDir>");
                Console.Error.WriteLine("       RommPlugin.CLI.exe --clean-orphans [pluginDir] [--dry-run]");
                Console.Error.WriteLine("       RommPlugin.CLI.exe --repair-wrappers [pluginDir] [--dry-run]");
                Console.Error.WriteLine("       RommPlugin.CLI.exe --fix-installations [pluginDir] [--dry-run]");
                return 1;
            }

            if (args[0] == "--fix-installations")
            {
                var dryRun = args.Contains("--dry-run");
                var pluginDir = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
                if (string.IsNullOrWhiteSpace(pluginDir))
                    pluginDir = AppDomain.CurrentDomain.BaseDirectory;
                return FixInstallations(pluginDir, dryRun);
            }

            if (args[0] == "--clean-orphans")
            {
                var dryRun = args.Contains("--dry-run");
                var pluginDir = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
                if (string.IsNullOrWhiteSpace(pluginDir))
                    pluginDir = AppDomain.CurrentDomain.BaseDirectory;
                return CleanOrphans(pluginDir, dryRun);
            }

            if (args[0] == "--repair-wrappers")
            {
                var dryRun = args.Contains("--dry-run");
                var pluginDir = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
                if (string.IsNullOrWhiteSpace(pluginDir))
                    pluginDir = AppDomain.CurrentDomain.BaseDirectory;
                return RepairWrappers(pluginDir, dryRun);
            }

            if (args[0] == "--reconcile-dry-run" && args.Length >= 3)
            {
                return ReconcileDryRun(args[1], args[2]);
            }

            if (args[0] == "--remove-all" && args.Length >= 2)
            {
                var restart = args.Contains("--restart");
                var launchBoxExe = restart && args.Length >= 4 ? args[3] : null;
                return RemoveAllRommFull(args[1], restart, launchBoxExe);
            }

            if (args[0] == "--apply-update" && args.Length >= 4)
            {
                return ApplyPluginUpdate(args[1], args[2], args[3]);
            }

            var jsonPath = args[0];
            if (!File.Exists(jsonPath))
            {
                Console.Error.WriteLine($"JSON file not found: {jsonPath}");
                return 2;
            }

            try
            {
                var json = File.ReadAllText(jsonPath);
                var request = JsonConvert.DeserializeObject<SyncRequest>(json);
                if (request == null)
                {
                    Console.Error.WriteLine("Failed to parse JSON request");
                    return 3;
                }

                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                var dataDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "Data"));
                var launchBoxExe = request.LaunchBoxExe ?? Path.GetFullPath(Path.Combine(baseDir, "..", "..", "LaunchBox.exe"));

                if (!Directory.Exists(dataDir))
                {
                    Console.Error.WriteLine($"Data directory not found: {dataDir}");
                    return 4;
                }

                var parentsXmlPath = Path.Combine(dataDir, "Parents.xml");
                if (!File.Exists(parentsXmlPath))
                {
                    Console.Error.WriteLine($"Parents.xml not found: {parentsXmlPath}");
                    return 5;
                }

                Console.WriteLine($"DataDir: {dataDir}");
                Console.WriteLine($"Parents.xml: {parentsXmlPath}");
                Console.WriteLine($"RestartLaunchBox: {request.RestartLaunchBox}");
                Console.WriteLine($"AllCategories: {request.AllCategories?.Count ?? 0} [{string.Join(", ", request.AllCategories ?? new List<string>())}]");
                Console.WriteLine($"CategoriesWithGames: {request.CategoriesWithGames?.Count ?? 0} [{string.Join(", ", request.CategoriesWithGames ?? new List<string>())}]");
                Console.WriteLine($"CategoryPlatforms keys: {request.CategoryPlatforms?.Keys?.Count ?? 0} [{string.Join(", ", request.CategoryPlatforms?.Keys?.Where(k => !string.IsNullOrEmpty(k)) ?? Enumerable.Empty<string>())}]");
                LogToFile($"CLI started: restart={request.RestartLaunchBox}, categories={request.CategoriesWithGames?.Count ?? 0}, platforms={request.CategoryPlatforms?.Values?.Sum(l => l.Count) ?? 0}");

                BackupXml(parentsXmlPath, dataDir);

                var doc = XDocument.Load(parentsXmlPath);
                var root = doc.Root;
                if (root == null)
                {
                    Console.Error.WriteLine("Parents.xml has no root element");
                    return 6;
                }

                var changed = false;

                changed |= EnsureRootRomM(root);
                changed |= FixCategories(root, request.AllCategories);
                changed |= FixPlatforms(root, request.CategoryPlatforms);
                changed |= DeduplicatePlatforms(root);
                changed |= RemoveOrphans(root, request.CategoriesWithGames);
                changed |= RemoveLegacyInstalledPlaylists(dataDir, root);

                if (changed)
                {
                    doc.Save(parentsXmlPath);
                    Console.WriteLine("Parents.xml saved successfully");
                }
                else
                {
                    Console.WriteLine("No changes needed");
                }

                if (request.RestartLaunchBox)
                {
                    LogToFile($"Restart path: launchBoxExe={launchBoxExe}, exists={File.Exists(launchBoxExe)}");
                    if (File.Exists(launchBoxExe))
                    {
                        LogToFile($"Restarting LaunchBox from: {launchBoxExe}");
                        RestartLaunchBox(launchBoxExe);
                    }
                    else
                    {
                        LogToFile($"LaunchBox.exe NOT FOUND at: {launchBoxExe}");
                    }
                }

                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Fatal error: {ex}");
                return 99;
            }
        }

        static int RemoveAllRomm(string dataDir)
        {
            try
            {
                Console.WriteLine("=== Remove All RomM ===");
                LogToFile("RemoveAllRomm started");

                BackupXml(Path.Combine(dataDir, "Parents.xml"), dataDir);
                BackupXml(Path.Combine(dataDir, RommConstants.PlatformsFile), dataDir);

                var parentsPath = Path.Combine(dataDir, "Parents.xml");
                if (File.Exists(parentsPath))
                {
                    var doc = XDocument.Load(parentsPath);
                    var root = doc.Root;
                    if (root != null)
                    {
                        var removed = root.Elements("Parent")
                            .Where(p =>
                            {
                                var name = (string)p.Element("PlatformCategoryName") ?? "";
                                var platform = (string)p.Element("PlatformName") ?? "";
                                var playlistId = (string)p.Element("PlaylistId") ?? "";
                                var parentCat = (string)p.Element("ParentPlatformCategoryName") ?? "";

                                return name.StartsWith(RommConstants.RootCategoryName) || platform.StartsWith(RommConstants.RootCategoryName)
                                    || parentCat.StartsWith(RommConstants.RootCategoryName)
                                    || (playlistId != "" && IsRommPlaylist(dataDir, playlistId));
                            })
                            .ToList();

                        foreach (var el in removed)
                            el.Remove();

                        doc.Save(parentsPath);
                        Console.WriteLine($"Removed {removed.Count} entries from Parents.xml");
                        LogToFile($"RemoveAllRomm: removed {removed.Count} entries from Parents.xml");
                    }
                }

                var platformsPath = Path.Combine(dataDir, RommConstants.PlatformsFile);
                if (File.Exists(platformsPath))
                {
                    var doc = XDocument.Load(platformsPath);
                    var root = doc.Root;
                    if (root != null)
                    {
                        var removed = root.Elements("PlatformCategory")
                            .Where(p => ((string)p.Element("Name") ?? "").StartsWith(RommConstants.RootCategoryName))
                            .ToList();

                        foreach (var el in removed)
                            el.Remove();

                        doc.Save(platformsPath);
                        Console.WriteLine($"Removed {removed.Count} PlatformCategory entries from Platforms.xml");
                        LogToFile($"RemoveAllRomm: removed {removed.Count} PlatformCategory entries from Platforms.xml");
                    }
                }

                var playlistsDir = Path.Combine(dataDir, "Playlists");
                if (Directory.Exists(playlistsDir))
                {
                    var files = Directory.GetFiles(playlistsDir, RommConstants.PlaylistPrefix + "*.xml");
                    foreach (var file in files)
                    {
                        try
                        {
                            File.Delete(file);
                            Console.WriteLine($"Deleted playlist: {Path.GetFileName(file)}");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Warning: could not delete {Path.GetFileName(file)}: {ex.Message}");
                        }
                    }
                    LogToFile($"RemoveAllRomm: deleted {files.Length} playlist files");
                }

                Console.WriteLine("=== Remove All RomM completed ===");
                LogToFile("RemoveAllRomm completed");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                LogToFile($"RemoveAllRomm error: {ex}");
                return 99;
            }
        }

        static int RemoveAllRommFull(string dataDir, bool restart, string launchBoxExe)
        {
            try
            {
                Console.WriteLine("=== Remove All RomM (Full) ===");
                LogToFile("RemoveAllRommFull started");

                if (restart && !string.IsNullOrEmpty(launchBoxExe) && File.Exists(launchBoxExe))
                {
                    Console.WriteLine("Stopping LaunchBox...");
                    LogToFile("RemoveAllRommFull: killing LaunchBox before cleanup");
                    KillLaunchBox();
                    System.Threading.Thread.Sleep(2000);
                }

                var baseResult = RemoveAllRomm(dataDir);
                if (baseResult != 0) return baseResult;

                RemovePlatformFiles(dataDir);
                RemovePluginStorageFiles();
                ClearSettingsPlatforms();
                RemoveRomsFolder();

                Console.WriteLine("=== Remove All RomM (Full) completed ===");
                LogToFile("RemoveAllRommFull completed");

                if (restart && !string.IsNullOrEmpty(launchBoxExe) && File.Exists(launchBoxExe))
                {
                    Console.WriteLine("Restarting LaunchBox...");
                    StartLaunchBox(launchBoxExe);
                }

                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                LogToFile($"RemoveAllRommFull error: {ex}");
                return 99;
            }
        }

        static bool IsRommPlaylist(string dataDir, string playlistId)
        {
            var playlistsDir = Path.Combine(dataDir, "Playlists");
            if (!Directory.Exists(playlistsDir))
                return false;

            foreach (var file in Directory.GetFiles(playlistsDir, RommConstants.PlaylistPrefix + "*.xml"))
            {
                try
                {
                    var doc = XDocument.Load(file);
                    var id = (string)doc.Root?.Element("Playlist")?.Element("PlaylistId");
                    if (id == playlistId)
                        return true;
                }
                catch { }
            }
            return false;
        }

        static string GetBackupDir(string dataDir)
        {
            var backupDir = Path.Combine(dataDir, RommConstants.BackupFolderName);
            if (!Directory.Exists(backupDir))
                Directory.CreateDirectory(backupDir);
            return backupDir;
        }

        static void BackupXml(string filePath, string dataDir)
        {
            if (!File.Exists(filePath))
                return;

            var backupDir = GetBackupDir(dataDir);
            var baseName = Path.GetFileNameWithoutExtension(filePath);
            var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var backupPath = Path.Combine(backupDir, $"{baseName}_{timestamp}.xml");

            File.Copy(filePath, backupPath, true);
            Console.WriteLine($"Backup created: {Path.GetFileName(backupPath)}");

            var backups = Directory.GetFiles(backupDir, baseName + "_*.xml")
                .OrderByDescending(f => File.GetLastWriteTime(f))
                .ToList();

            while (backups.Count >= 5)
            {
                var oldest = backups.Last();
                backups.RemoveAt(backups.Count - 1);
                try
                {
                    File.Delete(oldest);
                    Console.WriteLine($"Deleted old backup: {Path.GetFileName(oldest)}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Warning: could not delete backup {Path.GetFileName(oldest)}: {ex.Message}");
                }
            }
        }

        static bool EnsureRootRomM(XElement root)
        {
            var rootEntries = root.Elements("Parent")
                .Where(p => (string)p.Element("PlatformCategoryName") == RommConstants.RootCategoryName)
                .ToList();

            if (rootEntries.Count > 1)
            {
                var best = rootEntries
                    .OrderByDescending(e => e.Elements().Count(el => !string.IsNullOrEmpty(el.Value)))
                    .First();

                foreach (var dup in rootEntries.Where(e => e != best))
                {
                    dup.Remove();
                    Console.WriteLine("Removed duplicate root 'RomM' entry");
                }

                EnsureChildElements(best);
                return true;
            }

            if (rootEntries.Count == 1)
            {
                EnsureChildElements(rootEntries[0]);
                return false;
            }

            root.Add(new XElement("Parent",
                new XElement("PlatformName"),
                new XElement("PlaylistId"),
                new XElement("PlatformCategoryName", RommConstants.RootCategoryName),
                new XElement("ParentPlatformName"),
                new XElement("ParentPlaylistId"),
                new XElement("ParentPlatformCategoryName")
            ));
            Console.WriteLine("Created root 'RomM' category");
            return true;
        }

        static void EnsureChildElements(XElement entry)
        {
            var names = new[] { "PlatformName", "PlaylistId", "ParentPlatformName", "ParentPlaylistId", "ParentPlatformCategoryName" };
            foreach (var name in names)
            {
                if (entry.Element(name) == null)
                    entry.Add(new XElement(name));
            }
        }

        static bool FixCategories(XElement root, List<string> categoriesWithGames)
        {
            var changed = false;

            foreach (var category in categoriesWithGames)
            {
                var entries = root.Elements("Parent")
                    .Where(p => (string)p.Element("PlatformCategoryName"    ) == category)
                    .ToList();

                if (entries.Count > 1)
                {
                    var best = entries
                        .OrderByDescending(e => !string.IsNullOrEmpty((string)e.Element("ParentPlatformCategoryName")))
                        .ThenByDescending(e => e.Elements().Count(el => !string.IsNullOrEmpty(el.Value)))
                        .First();

                    foreach (var dup in entries.Where(e => e != best))
                    {
                        dup.Remove();
                        Console.WriteLine($"Removed duplicate entry for '{category}'");
                        changed = true;
                    }

                    EnsureChildElements(best);
                    changed |= SetParentCategory(best, RommConstants.RootCategoryName);
                }
                else if (entries.Count == 1)
                {
                    EnsureChildElements(entries[0]);
                    changed |= SetParentCategory(entries[0], RommConstants.RootCategoryName);
                }
                else
                {
                    root.Add(new XElement("Parent",
                        new XElement("PlatformName"),
                        new XElement("PlaylistId"),
                        new XElement("PlatformCategoryName", category),
                        new XElement("ParentPlatformName"),
                        new XElement("ParentPlaylistId"),
                        new XElement("ParentPlatformCategoryName", RommConstants.RootCategoryName)
                    ));
                    Console.WriteLine($"Created category '{category}' with parent '{RommConstants.RootCategoryName}'");
                    changed = true;
                }
            }

            return changed;
        }

        static bool FixPlatforms(XElement root, Dictionary<string, List<string>> categoryPlatforms)
        {
            var changed = false;

            foreach (var kvp in categoryPlatforms)
            {
                var categoryName = kvp.Key;
                foreach (var platformName in kvp.Value)
                {
                    var entries = root.Elements("Parent")
                        .Where(p => (string)p.Element("PlatformName") == platformName)
                        .ToList();

                    if (entries.Count == 0)
                    {
                        root.Add(new XElement("Parent",
                            new XElement("PlatformName", platformName),
                            new XElement("PlaylistId"),
                            new XElement("PlatformCategoryName"),
                            new XElement("ParentPlatformName"),
                            new XElement("ParentPlaylistId"),
                            new XElement("ParentPlatformCategoryName", categoryName)
                        ));
                        Console.WriteLine($"Created platform '{platformName}' with parent '{categoryName}'");
                        changed = true;
                    }
                    else
                    {
                        foreach (var entry in entries)
                        {
                            changed |= SetParentCategory(entry, categoryName);
                        }
                    }
                }
            }

            return changed;
        }

        static bool RemoveOrphans(XElement root, List<string> categoriesWithGames)
        {
            var changed = false;

            var orphanCategories = root.Elements("Parent")
                .Where(p =>
                {
                    var name = (string)p.Element("PlatformCategoryName") ?? "";
                    return name.StartsWith(RommConstants.PlatformPrefix) && !categoriesWithGames.Contains(name);
                })
                .ToList();

            foreach (var orphan in orphanCategories)
            {
                var name = (string)orphan.Element("PlatformCategoryName");
                orphan.Remove();
                Console.WriteLine($"Removed obsolete category '{name}'");
                changed = true;
            }

            return changed;
        }

        /// <summary>
        /// Deletes the "Installed" / "Installed Games" playlists generated by
        /// older plugin versions and drops their links from Parents.xml.
        /// Playlist generation no longer exists; this keeps upgraded installs
        /// from showing the stale nodes forever. User playlists are untouched.
        /// </summary>
        static bool RemoveLegacyInstalledPlaylists(string dataDir, XElement root)
        {
            var playlistsDir = Path.Combine(dataDir, "Playlists");
            if (!Directory.Exists(playlistsDir))
                return false;

            var changed = false;
            var deletedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var diskStateKnown = true;

            foreach (var file in Directory.GetFiles(playlistsDir, "*.xml"))
            {
                var fileName = Path.GetFileName(file);
                try
                {
                    var doc = XDocument.Load(file);
                    var playlist = doc.Root?.Element("Playlist");
                    var playlistId = (string)playlist?.Element("PlaylistId");
                    if (string.IsNullOrEmpty(playlistId))
                        continue;

                    var filters = doc.Root?.Elements("PlaylistFilter")
                        .Select(f => new PlaylistFilterInfo(
                            (string)f.Element("FieldKey"),
                            (string)f.Element("ComparisonTypeKey")))
                        .ToList() ?? new List<PlaylistFilterInfo>();

                    if (!LegacyPlaylistDecider.IsLegacyInstalledPlaylist((string)playlist.Element("Name"), filters))
                    {
                        existingIds.Add(playlistId);
                        continue;
                    }

                    deletedIds.Add(playlistId);
                    try
                    {
                        File.Delete(file);
                        Console.WriteLine($"Removed legacy playlist '{fileName}'");
                        changed = true;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Warning: could not delete legacy playlist '{fileName}': {ex.Message}");
                    }
                }
                catch (Exception ex)
                {
                    diskStateKnown = false;
                    Console.WriteLine($"Warning: could not inspect playlist '{fileName}': {ex.Message}");
                }
            }

            // Without a trustworthy view of the remaining files we only remove
            // links to playlists we actually identified as legacy.
            var knownIds = diskStateKnown ? existingIds : null;

            var linksToRemove = root.Elements("Parent")
                .Where(p => LegacyPlaylistDecider.ShouldRemoveLink(
                    (string)p.Element("PlaylistId"),
                    (string)p.Element("PlatformName"),
                    (string)p.Element("PlatformCategoryName"),
                    (string)p.Element("ParentPlatformCategoryName"),
                    deletedIds,
                    knownIds))
                .ToList();

            foreach (var link in linksToRemove)
            {
                var playlistId = (string)link.Element("PlaylistId");
                link.Remove();
                Console.WriteLine($"Removed legacy playlist link '{playlistId}'");
                changed = true;
            }

            return changed;
        }

        static bool SetParentCategory(XElement entry, string parentCategory)
        {
            var parentEl = entry.Element("ParentPlatformCategoryName");
            if (parentEl == null)
            {
                entry.Add(new XElement("ParentPlatformCategoryName", parentCategory));
                Console.WriteLine($"Set parent '{parentCategory}' on entry");
                return true;
            }

            if (string.IsNullOrEmpty(parentEl.Value) || parentEl.Value != parentCategory)
            {
                parentEl.Value = parentCategory;
                Console.WriteLine($"Set parent '{parentCategory}' on entry");
                return true;
            }

            return false;
        }

        static bool DeduplicatePlatforms(XElement root)
        {
            var changed = false;
            var platformEntries = root.Elements("Parent")
                .Where(p => !string.IsNullOrEmpty((string)p.Element("PlatformName")))
                .ToList();

            var grouped = platformEntries
                .GroupBy(p => (string)p.Element("PlatformName"))
                .Where(g => g.Count() > 1);

            foreach (var group in grouped)
            {
                var best = group
                    .OrderByDescending(e => !string.IsNullOrEmpty((string)e.Element("ParentPlatformCategoryName")))
                    .ThenByDescending(e => e.Elements().Count(el => !string.IsNullOrEmpty(el.Value)))
                    .First();

                foreach (var dup in group.Where(e => e != best))
                {
                    dup.Remove();
                    Console.WriteLine($"Removed duplicate platform entry '{group.Key}'");
                    changed = true;
                }
            }

            return changed;
        }

        static void RemovePlatformFiles(string dataDir)
        {
            var platformsDir = Path.Combine(dataDir, "Platforms");
            if (!Directory.Exists(platformsDir)) return;

            var files = Directory.GetFiles(platformsDir, RommConstants.PlaylistPrefix + "*.xml");
            foreach (var file in files)
            {
                try
                {
                    File.Delete(file);
                    Console.WriteLine($"Deleted platform file: {Path.GetFileName(file)}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Warning: could not delete {Path.GetFileName(file)}: {ex.Message}");
                }
            }
            LogToFile($"RemoveAllRommFull: deleted {files.Length} platform files");
        }

        static void RemovePluginStorageFiles()
        {
            var pluginDir = AppDomain.CurrentDomain.BaseDirectory;
            var filesToDelete = new[] { RommConstants.InstalledGamesFile, RommConstants.DownloadStateFile, RommConstants.SyncInformationFile };
            foreach (var fileName in filesToDelete)
            {
                var path = Path.Combine(pluginDir, fileName);
                if (File.Exists(path))
                {
                    try
                    {
                        File.Delete(path);
                        Console.WriteLine($"Deleted plugin file: {fileName}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Warning: could not delete {fileName}: {ex.Message}");
                    }
                }
            }
            LogToFile("RemoveAllRommFull: cleaned plugin storage files");
        }

        static void ClearSettingsPlatforms()
        {
            var pluginDir = AppDomain.CurrentDomain.BaseDirectory;
            var settingsPath = Path.Combine(pluginDir, "settings.json");
            if (!File.Exists(settingsPath)) return;

            try
            {
                var json = File.ReadAllText(settingsPath);
                var settings = JsonConvert.DeserializeObject<Dictionary<string, object>>(json);
                if (settings == null) return;

                settings["LastSelectedPlatformIds"] = new List<object>();

                var output = JsonConvert.SerializeObject(settings, Formatting.Indented);
                File.WriteAllText(settingsPath, output);
                Console.WriteLine("Cleared platform selection from settings.json");
                LogToFile("RemoveAllRommFull: cleared LastSelectedPlatformIds");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: could not clear settings: {ex.Message}");
            }
        }

        static void RemoveRomsFolder()
        {
            var pluginDir = AppDomain.CurrentDomain.BaseDirectory;
            var settingsPath = Path.Combine(pluginDir, "settings.json");
            if (!File.Exists(settingsPath)) return;

            try
            {
                var json = File.ReadAllText(settingsPath);
                var settings = JsonConvert.DeserializeObject<Dictionary<string, object>>(json);
                if (settings == null || !settings.ContainsKey("RomsPath")) return;

                var romsPath = settings["RomsPath"]?.ToString();
                if (string.IsNullOrEmpty(romsPath)) return;

                var romsDir = Path.Combine(romsPath, RommConstants.RomsSubfolder);
                if (Directory.Exists(romsDir))
                {
                    Directory.Delete(romsDir, true);
                    Console.WriteLine($"Deleted roms folder: {romsDir}");
                    LogToFile($"RemoveAllRommFull: deleted roms folder: {romsDir}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: could not delete roms folder: {ex.Message}");
                LogToFile($"RemoveAllRommFull: failed to delete roms folder: {ex.Message}");
            }
        }

        static int ApplyPluginUpdate(string updateDir, string pluginDir, string launchBoxExe)
        {
            bool createdNew;
            using (var mutex = new System.Threading.Mutex(true, @"Global\RomMPlugin_Update", out createdNew))
            {
                if (!createdNew)
                {
                    Console.WriteLine("Another update is already in progress, exiting.");
                    LogToFile("ApplyUpdate: another updater instance is already running, exiting.");
                    return 0;
                }

                return ApplyPluginUpdateCore(updateDir, pluginDir, launchBoxExe);
            }
        }

        static int ApplyPluginUpdateCore(string updateDir, string pluginDir, string launchBoxExe)
        {
            LogToFile($"ApplyUpdate started: updateDir={updateDir}, pluginDir={pluginDir}, launchBoxExe={launchBoxExe}");
            Console.WriteLine("RomM Plugin Update - Applying pending update...");

            var shown = UpdateStatusForm.ShowOnDedicatedThread();
            var progress = shown.Item1;
            _closeStatusForm = shown.Item2;
            if (progress != null)
                progress.Indeterminate("Iniciando atualização...");

            var zipPath = Path.Combine(updateDir, UpdateInstaller.PendingZipFileName);
            var version = ReadPendingVersion(updateDir);
            if (!File.Exists(zipPath))
            {
                Console.Error.WriteLine($"Update archive not found: {zipPath}");
                LogToFile($"ApplyUpdate failed: archive not found: {zipPath}");
                CloseStatusForm();
                return 1;
            }

            var extractDir = Path.Combine(updateDir, "extracted");

            try
            {
                if (Directory.Exists(extractDir))
                    Directory.Delete(extractDir, true);
                Directory.CreateDirectory(extractDir);

                ZipFile.ExtractToDirectory(zipPath, extractDir);
                Console.WriteLine("Update archive extracted");
                LogToFile("ApplyUpdate: archive extracted");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not extract update: {ex.Message}");
                LogToFile($"ApplyUpdate failed to extract: {ex.Message}");
                CleanupUpdateDir(updateDir);
                CloseStatusForm();
                return 2;
            }

            var sourceDir = FindUpdatePluginDirectory(extractDir);
            if (sourceDir == null)
            {
                Console.Error.WriteLine("Could not find plugin directory in downloaded archive");
                LogToFile("ApplyUpdate failed: plugin directory not found in archive");
                CleanupUpdateDir(updateDir);
                CloseStatusForm();
                return 3;
            }

            Console.WriteLine("Waiting for LaunchBox to close...");
            LogToFile("ApplyUpdate: killing LaunchBox processes");
            if (progress != null)
                progress.Indeterminate("Fechando o LaunchBox, aguarde...");
            KillLaunchBox();
            WaitForLaunchBoxExit();

            if (progress != null)
                progress.Indeterminate("Copiando arquivos da atualização...");
            var copied = CopyDirectoryWithRetry(sourceDir, pluginDir, progress);
            if (!copied)
            {
                Console.Error.WriteLine("Could not copy update files (files still locked)");
                LogToFile("ApplyUpdate failed: could not copy files after retries");
                MarkApplyFailed(updateDir);
                StartLaunchBoxIfExists(launchBoxExe);
                return 4;
            }

            Console.WriteLine("Update files copied");
            LogToFile("ApplyUpdate: files copied successfully");

            ReconcileObsoleteFiles(sourceDir, pluginDir, dryRun: false);

            if (progress != null)
                progress.Indeterminate("Verificando arquivos instalados...");
            if (!VerifyInstalledVersion(pluginDir, version))
            {
                Console.Error.WriteLine($"Installed files do not match update {version}");
                LogToFile($"ApplyUpdate failed: installed version mismatch for update {version}");
                MarkApplyFailed(updateDir);
                StartLaunchBoxIfExists(launchBoxExe);
                return 5;
            }

            LogToFile($"ApplyUpdate: installed version verified ({version})");

            StartLaunchBoxIfExists(launchBoxExe);

            CleanupUpdateDir(updateDir);
            Console.WriteLine("Update applied and staging files removed");
            LogToFile("ApplyUpdate completed successfully, update dir removed");
            return 0;
        }

        static string ReadPendingVersion(string updateDir)
        {
            try
            {
                var path = Path.Combine(updateDir, UpdateInstaller.PendingVersionFileName);
                if (File.Exists(path))
                    return File.ReadAllText(path).Trim();
            }
            catch (Exception ex)
            {
                LogToFile($"ApplyUpdate: could not read pending version: {ex.Message}");
            }

            return null;
        }

        static string FindUpdatePluginDirectory(string rootDir)
        {
            const string pluginName = "RomM LaunchBox Integration";

            var directPath = Path.Combine(rootDir, pluginName);
            if (Directory.Exists(directPath))
                return directPath;

            var found = Directory.GetDirectories(rootDir, pluginName, SearchOption.AllDirectories);
            if (found.Length > 0)
                return found[0];

            var dllPaths = Directory.GetFiles(rootDir, "RommPlugin.dll", SearchOption.AllDirectories);
            if (dllPaths.Length > 0)
                return Path.GetDirectoryName(dllPaths[0]);

            return null;
        }

        static void WaitForLaunchBoxExit()
        {
            for (var i = 0; i < 60; i++)
            {
                var remaining = Process.GetProcessesByName("LaunchBox");
                if (remaining.Length == 0)
                    return;
                System.Threading.Thread.Sleep(500);
            }

            LogToFile("ApplyUpdate: LaunchBox processes still alive after 30s, forcing kill");
            foreach (var proc in Process.GetProcessesByName("LaunchBox"))
            {
                try { proc.Kill(); } catch { }
            }
            System.Threading.Thread.Sleep(2000);
        }

        static bool CopyDirectoryWithRetry(string sourceDir, string destDir, UpdateStatusForm.Reporter progress = null)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories);
            }
            catch (Exception ex)
            {
                LogToFile($"ApplyUpdate: could not list update files: {ex.Message}");
                return false;
            }

            for (var attempt = 0; attempt < 60; attempt++)
            {
                try
                {
                    foreach (var dir in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                        Directory.CreateDirectory(dir.Replace(sourceDir, destDir));
                    Directory.CreateDirectory(destDir);

                    var done = 0;
                    foreach (var file in files)
                    {
                        File.Copy(file, file.Replace(sourceDir, destDir), true);
                        done++;
                        if (progress != null)
                            progress.Progress(
                                $"Copiando arquivos da atualização... ({done}/{files.Length})",
                                done, files.Length);
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    if (attempt == 0)
                        LogToFile($"ApplyUpdate: copy attempt failed, retrying up to 30s: {ex.Message}");
                    System.Threading.Thread.Sleep(500);
                }
            }

            return false;
        }

        /// <summary>
        /// Makes the update idempotent: removes deployed files that are neither part
        /// of the update package nor protected runtime data. Directories left empty
        /// are removed as well (never the plugin dir itself or protected dirs).
        /// </summary>
        static void ReconcileObsoleteFiles(string sourceDir, string pluginDir, bool dryRun)
        {
            try
            {
                if (!Directory.Exists(sourceDir) || !Directory.Exists(pluginDir))
                    return;

                var package = Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories)
                    .Select(f => GetRelativePath(sourceDir, f));
                var deployed = Directory.GetFiles(pluginDir, "*", SearchOption.AllDirectories)
                    .Select(f => GetRelativePath(pluginDir, f));

                var obsolete = UpdateReconcile.ComputeObsoleteFiles(deployed, package);

                foreach (var rel in obsolete)
                {
                    var full = Path.Combine(pluginDir, rel);
                    if (dryRun)
                    {
                        Console.WriteLine($"[dry-run] Would remove obsolete '{rel}'");
                        continue;
                    }

                    try
                    {
                        File.Delete(full);
                        Console.WriteLine($"Removed obsolete '{rel}'");
                        LogToFile($"ApplyUpdate: removed obsolete '{rel}'");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Warning: could not remove obsolete '{rel}': {ex.Message}");
                        LogToFile($"ApplyUpdate: could not remove obsolete '{rel}': {ex.Message}");
                    }
                }

                if (!dryRun)
                    RemoveEmptyDirs(pluginDir, pluginDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: reconcile failed: {ex.Message}");
                LogToFile($"ApplyUpdate: reconcile failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Repairs installed games saved from the old bulk-download endpoint,
        /// where every single-file game arrived zipped inside a
        /// <c>roms/&lt;platform&gt;/&lt;file&gt;</c> wrapper archive. Unwraps in place
        /// and updates <c>installed-games.json</c> when the real file name
        /// differs (for example <c>game.chd.zip</c> becomes <c>game.chd</c>).
        /// <c>--dry-run</c> only prints what would be unwrapped.
        /// </summary>
        static int RepairWrappers(string pluginDir, bool dryRun)
        {
            try
            {
                Console.WriteLine("=== RomM Legacy Wrapper Archive Repair ===");
                LogToFile($"RepairWrappers started: pluginDir={pluginDir}, dryRun={dryRun}");

                if (!Directory.Exists(pluginDir))
                {
                    Console.Error.WriteLine($"Plugin directory not found: {pluginDir}");
                    return 1;
                }

                var installedPath = Path.Combine(pluginDir, RommConstants.InstalledGamesFile);
                if (!File.Exists(installedPath))
                {
                    Console.Error.WriteLine($"{RommConstants.InstalledGamesFile} not found: {installedPath}");
                    return 2;
                }

                InstalledGamesFile file;
                try
                {
                    file = JsonConvert.DeserializeObject<InstalledGamesFile>(File.ReadAllText(installedPath));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Could not read {RommConstants.InstalledGamesFile}: {ex.Message}");
                    return 3;
                }

                if (file?.Games == null || file.Games.Count == 0)
                {
                    Console.WriteLine("No installed game records found.");
                    return 0;
                }

                if (Process.GetProcessesByName("LaunchBox").Length > 0)
                {
                    Console.WriteLine("Warning: LaunchBox is running. Close it so your records are not overwritten while repairing.");
                }

                var summary = LegacyWrapperRepairRunner.RepairAll(file, dryRun, message =>
                {
                    Console.WriteLine(message);
                    LogToFile(message);
                }, pluginDir);

                Console.WriteLine($"Scanned {summary.Inspected} file record(s): {summary.WrappersFound} legacy wrapper archive(s) found.");
                if (dryRun)
                {
                    Console.WriteLine($"[dry-run] {summary.WrappersFound} archive(s) would be repaired. Nothing was changed.");
                }
                else
                {
                    Console.WriteLine($"Repaired {summary.Repaired} archive(s), {summary.Failed} failed.");
                }

                LogToFile($"RepairWrappers completed: scanned={summary.Inspected}, wrappers={summary.WrappersFound}, repaired={summary.Repaired}, failed={summary.Failed}, dryRun={dryRun}");
                return summary.Failed > 0 ? 4 : 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                LogToFile($"RepairWrappers error: {ex}");
                return 99;
            }
        }

        /// <summary>
        /// Unified global maintenance command: repairs wrapper archives/state
        /// and then removes orphans using the freshly repaired records/state.
        /// <c>--dry-run</c> only prints what would be fixed/removed.
        /// </summary>
        static int FixInstallations(string pluginDir, bool dryRun)
        {
            try
            {
                Console.WriteLine("=== RomM Fix Installation ===");
                LogToFile($"FixInstallations started: pluginDir={pluginDir}, dryRun={dryRun}");

                if (!Directory.Exists(pluginDir))
                {
                    Console.Error.WriteLine($"Plugin directory not found: {pluginDir}");
                    return 1;
                }

                var settingsPath = Path.Combine(pluginDir, "settings.json");
                if (!File.Exists(settingsPath))
                {
                    Console.Error.WriteLine($"settings.json not found: {settingsPath}");
                    return 2;
                }

                var settings = JsonConvert.DeserializeObject<RommPluginSettings>(File.ReadAllText(settingsPath));
                var romsPath = settings?.RomsPath;
                if (string.IsNullOrWhiteSpace(romsPath))
                {
                    Console.Error.WriteLine("RomsPath is not configured in settings.json");
                    return 3;
                }

                var statePath = Path.Combine(pluginDir, RommConstants.DownloadStateFile);
                DownloadState initialState = null;
                if (File.Exists(statePath))
                {
                    var initialRead = DownloadStateIO.Read(statePath);
                    if (!initialRead.Success)
                    {
                        Console.Error.WriteLine($"Could not read {RommConstants.DownloadStateFile}: {initialRead.Error}");
                        return 5;
                    }
                    initialState = initialRead.Missing ? null : initialRead.State;
                }

                var installedPath = Path.Combine(pluginDir, RommConstants.InstalledGamesFile);
                var file = File.Exists(installedPath)
                    ? JsonConvert.DeserializeObject<InstalledGamesFile>(File.ReadAllText(installedPath)) ?? new InstalledGamesFile()
                    : new InstalledGamesFile();

                Console.WriteLine(dryRun
                    ? "Scanning installations (dry-run, nothing will be changed)..."
                    : "Repairing installations...");
                var repair = LegacyWrapperRepairRunner.RepairAll(file, dryRun, message =>
                {
                    Console.WriteLine("  " + message);
                    LogToFile("FixInstallations repair: " + message);
                }, pluginDir);

                // Fresh records/state after the repair so cleanup protects every
                // path that was just fixed and sees any newly re-queued item.
                var freshRecords = file.Games ?? new List<InstalledGameRecord>();
                var freshState = initialState;
                if (!dryRun)
                {
                    if (File.Exists(installedPath))
                    {
                        var refreshed = JsonConvert.DeserializeObject<InstalledGamesFile>(File.ReadAllText(installedPath));
                        if (refreshed?.Games != null)
                            freshRecords = refreshed.Games;
                    }
                    freshState = null;
                    if (File.Exists(statePath))
                    {
                        var freshRead = DownloadStateIO.Read(statePath);
                        if (!freshRead.Success)
                        {
                            Console.Error.WriteLine($"Warning: could not read {RommConstants.DownloadStateFile} after repair; orphan cleanup skipped.");
                            LogToFile("FixInstallations: state unreadable after repair; cleanup skipped");
                        }
                        else
                        {
                            freshState = freshRead.Missing ? null : freshRead.State;
                        }
                    }
                }

                var items = freshState?.Items ?? new List<DownloadItem>();
                var plan = RommOrphanCleanupPlanner.Build(new OrphanCleanupOptions
                {
                    RomsRoot = romsPath,
                    PluginFolder = pluginDir,
                    QueueItems = items,
                    InstalledRecords = freshRecords,
                });

                var cleanup = RommOrphanCleanupPlanner.Execute(plan, romsPath, pluginDir, dryRun);

                if (dryRun)
                {
                    Console.WriteLine($"[dry-run] Repair: {repair.WrappersFound} installation(s) would be repaired, {repair.Failed} would fail.");
                    Console.WriteLine($"[dry-run] Cleanup: {plan.TotalEntries} orphan path(s) would be removed ({FormatBytes(plan.TotalBytes)}). Nothing was changed.");
                }
                else
                {
                    Console.WriteLine($"Installations repaired: {repair.Repaired}, failed: {repair.Failed}.");
                    Console.WriteLine($"Orphans removed: {cleanup.TotalRemoved} path(s) ({FormatBytes(cleanup.BytesFreed)} freed).");
                }

                LogToFile(
                    $"FixInstallations completed: dryRun={dryRun}, wrappers={repair.WrappersFound}, " +
                    $"repaired={repair.Repaired}, failed={repair.Failed}, orphans={plan.TotalEntries}, " +
                    $"removed={cleanup.TotalRemoved}, bytes={cleanup.BytesFreed}");
                return repair.Failed > 0 ? 4 : 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                LogToFile($"FixInstallations error: {ex}");
                return 99;
            }
        }

        /// <summary>
        /// Explicit orphan cleanup. Removes staging dirs, stale .part files and
        /// files left by Failed/Cancelled queue rows that no active install
        /// record owns. <c>--dry-run</c> only prints the plan.
        /// </summary>
        static int CleanOrphans(string pluginDir, bool dryRun)
        {
            try
            {
                Console.WriteLine("=== RomM Orphan Cleanup ===");
                LogToFile($"CleanOrphans started: pluginDir={pluginDir}, dryRun={dryRun}");

                if (!Directory.Exists(pluginDir))
                {
                    Console.Error.WriteLine($"Plugin directory not found: {pluginDir}");
                    return 1;
                }

                var settingsPath = Path.Combine(pluginDir, "settings.json");
                if (!File.Exists(settingsPath))
                {
                    Console.Error.WriteLine($"settings.json not found: {settingsPath}");
                    return 2;
                }

                var settings = JsonConvert.DeserializeObject<RommPluginSettings>(File.ReadAllText(settingsPath));
                var romsPath = settings?.RomsPath;
                if (string.IsNullOrWhiteSpace(romsPath))
                {
                    Console.Error.WriteLine("RomsPath is not configured in settings.json");
                    return 3;
                }

                var items = new List<DownloadItem>();
                var statePath = Path.Combine(pluginDir, RommConstants.DownloadStateFile);
                if (File.Exists(statePath))
                {
                    var stateRead = DownloadStateIO.Read(statePath);
                    if (stateRead.Success)
                    {
                        items.AddRange(stateRead.Items);
                    }
                    else
                    {
                        Console.WriteLine($"Warning: could not read {RommConstants.DownloadStateFile}: {stateRead.Error}");
                    }
                }

                var records = new List<InstalledGameRecord>();
                var installedPath = Path.Combine(pluginDir, RommConstants.InstalledGamesFile);
                if (File.Exists(installedPath))
                {
                    try
                    {
                        var file = JsonConvert.DeserializeObject<InstalledGamesFile>(File.ReadAllText(installedPath));
                        if (file?.Games != null)
                            records.AddRange(file.Games);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Warning: could not read {RommConstants.InstalledGamesFile}: {ex.Message}");
                    }
                }

                var plan = RommOrphanCleanupPlanner.Build(new OrphanCleanupOptions
                {
                    RomsRoot = romsPath,
                    PluginFolder = pluginDir,
                    QueueItems = items,
                    InstalledRecords = records,
                });

                Console.WriteLine(plan.TotalEntries == 0
                    ? "No orphans found."
                    : $"{(dryRun ? "[dry-run] Would remove" : "Removing")} {plan.TotalEntries} path(s), {FormatBytes(plan.TotalBytes)}:");

                foreach (var entry in plan.Entries.OrderByDescending(e => e.Bytes))
                {
                    Console.WriteLine($"  [{entry.Reason}] {FormatBytes(entry.Bytes),10}  {entry.Path}");
                }

                var result = RommOrphanCleanupPlanner.Execute(plan, romsPath, pluginDir, dryRun);

                Console.WriteLine(dryRun
                    ? $"[dry-run] {result.Planned.Count} path(s) would be removed ({FormatBytes(result.BytesFreed)}). Nothing was deleted."
                    : $"Removed {result.TotalRemoved} path(s), {FormatBytes(result.BytesFreed)} freed.");

                LogToFile($"CleanOrphans completed: dryRun={dryRun}, planned={plan.TotalEntries}, removed={result.TotalRemoved}, bytes={result.BytesFreed}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                LogToFile($"CleanOrphans error: {ex}");
                return 99;
            }
        }

        static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024)
                return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024L * 1024)
                return $"{bytes / (1024.0 * 1024):F1} MB";
            if (bytes >= 1024)
                return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }

        static int ReconcileDryRun(string pluginDir, string packageDir)
        {
            if (!Directory.Exists(pluginDir))
            {
                Console.Error.WriteLine($"Plugin directory not found: {pluginDir}");
                return 1;
            }
            if (!Directory.Exists(packageDir))
            {
                Console.Error.WriteLine($"Package directory not found: {packageDir}");
                return 1;
            }

            ReconcileObsoleteFiles(packageDir, pluginDir, dryRun: true);
            return 0;
        }

        static string GetRelativePath(string root, string full)
        {
            var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var fullPath = Path.GetFullPath(full);
            return fullPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)
                ? fullPath.Substring(rootFull.Length)
                : fullPath;
        }

        static void RemoveEmptyDirs(string root, string dir)
        {
            string[] subdirs = new string[0];
            try
            {
                subdirs = Directory.GetDirectories(dir);
            }
            catch
            {
                return;
            }

            foreach (var sub in subdirs)
                RemoveEmptyDirs(root, sub);

            if (!string.Equals(
                    Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase)
                && !IsProtectedDir(root, dir)
                && Directory.Exists(dir)
                && Directory.GetFiles(dir).Length == 0
                && Directory.GetDirectories(dir).Length == 0)
            {
                try
                {
                    Directory.Delete(dir);
                    Console.WriteLine($"Removed empty directory '{GetRelativePath(root, dir)}'");
                }
                catch
                {
                }
            }
        }

        static bool IsProtectedDir(string root, string dir)
        {
            var rel = GetRelativePath(root, dir).Replace('/', '\\').Trim('\\');
            return UpdateReconcile.ProtectedDirs
                .Any(p => string.Equals(rel, p.Replace('/', '\\').Trim('\\'), StringComparison.OrdinalIgnoreCase));
        }

        static void StartLaunchBoxIfExists(string launchBoxExe)
        {
            CloseStatusForm();

            if (!string.IsNullOrEmpty(launchBoxExe) && File.Exists(launchBoxExe))
            {
                StartLaunchBox(launchBoxExe);
            }
            else
            {
                Console.WriteLine($"LaunchBox.exe NOT FOUND at: {launchBoxExe}");
                LogToFile($"ApplyUpdate: LaunchBox.exe NOT FOUND at: {launchBoxExe}");
            }
        }

        static void MarkApplyFailed(string updateDir)
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(updateDir, UpdateInstaller.FailedMarkerFileName),
                    DateTime.UtcNow.ToString("o"));
                LogToFile("ApplyUpdate: failure marker written");
            }
            catch (Exception ex)
            {
                LogToFile($"ApplyUpdate: could not write failure marker: {ex.Message}");
            }
        }

        static bool VerifyInstalledVersion(string pluginDir, string expectedVersion)
        {
            try
            {
                if (string.IsNullOrEmpty(expectedVersion))
                    return true;

                Version expected;
                if (!Version.TryParse(expectedVersion, out expected))
                    return true;

                var installed = System.Reflection.AssemblyName
                    .GetAssemblyName(Path.Combine(pluginDir, "RommPlugin.Core.dll")).Version;
                if (installed == null)
                    return true;

                return installed.ToString(3) == expected.ToString(3);
            }
            catch (Exception ex)
            {
                LogToFile($"ApplyUpdate: could not verify installed version: {ex.Message}");
                return true;
            }
        }

        static void CleanupUpdateDir(string updateDir)
        {
            try
            {
                if (Directory.Exists(updateDir))
                    Directory.Delete(updateDir, true);
                Console.WriteLine("Update staging files removed");
                LogToFile($"ApplyUpdate: removed update dir {updateDir}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: could not remove update dir: {ex.Message}");
                LogToFile($"ApplyUpdate: could not remove update dir: {ex.Message}");
            }
        }

        static void KillLaunchBox()
        {
            var processes = Process.GetProcessesByName("LaunchBox");
            Console.WriteLine($"Found {processes.Length} LaunchBox process(es)");
            LogToFile($"Found {processes.Length} LaunchBox process(es)");
            foreach (var proc in processes)
            {
                try
                {
                    proc.Kill();
                    Console.WriteLine($"Killed process: {proc.ProcessName} (PID: {proc.Id})");
                    LogToFile($"Killed process: {proc.ProcessName} (PID: {proc.Id})");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Could not kill process {proc.ProcessName}: {ex.Message}");
                    LogToFile($"Could not kill process {proc.ProcessName}: {ex.Message}");
                }
            }
        }

        static void StartLaunchBox(string launchBoxExe)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = launchBoxExe,
                    WorkingDirectory = Path.GetDirectoryName(launchBoxExe)
                });
                Console.WriteLine("LaunchBox restarted successfully");
                LogToFile("LaunchBox restarted successfully");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not restart LaunchBox: {ex.Message}");
                LogToFile($"Could not restart LaunchBox: {ex.Message}");
            }
        }

        static void RestartLaunchBox(string launchBoxExe)
        {
            KillLaunchBox();
            System.Threading.Thread.Sleep(2000);
            StartLaunchBox(launchBoxExe);
        }
    }

    /// <summary>
    /// Represents the JSON request payload for the CLI hierarchy fix operation.
    /// Deserialized from the pending_hierarchy.json file created by the main plugin.
    /// </summary>
    public class SyncRequest
    {
        /// <summary>All RomM category names that exist on the server.</summary>
        [JsonProperty("AllCategories")]
        public List<string> AllCategories { get; set; } = new List<string>();

        /// <summary>Category names that contain at least one game with installed files.</summary>
        [JsonProperty("CategoriesWithGames")]
        public List<string> CategoriesWithGames { get; set; } = new List<string>();

        /// <summary>Mapping of category names to their list of platform names.</summary>
        [JsonProperty("CategoryPlatforms")]
        public Dictionary<string, List<string>> CategoryPlatforms { get; set; } = new Dictionary<string, List<string>>();

        /// <summary>When true, restarts LaunchBox after the hierarchy fix is complete.</summary>
        [JsonProperty("RestartLaunchBox")]
        public bool RestartLaunchBox { get; set; }

        /// <summary>Optional path to LaunchBox.exe for restart. Uses default path if null.</summary>
        [JsonProperty("LaunchBoxExe")]
        public string LaunchBoxExe { get; set; }
    }
}
