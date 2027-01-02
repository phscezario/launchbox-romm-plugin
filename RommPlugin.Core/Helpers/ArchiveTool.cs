using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;

namespace RommPlugin.Core.Helpers
{
    /// <summary>
    /// Result of inspecting an archive without fully extracting it.
    /// </summary>
    public sealed class ArchiveProbe
    {
        /// <summary>The inspected path.</summary>
        public string Path { get; set; }

        /// <summary>True when the file is a readable archive (central directory/list is readable).</summary>
        public bool IsArchive { get; set; }

        /// <summary>True when the archive contains a <c>_launchbox.json</c> entry.</summary>
        public bool HasLaunchboxConfig { get; set; }

        /// <summary>Number of entries found (0 when the archive could not be read).</summary>
        public int EntryCount { get; set; }

        /// <summary>True when the listing was produced by 7-Zip (tolerant to Zip64/streaming).</summary>
        public bool ListedBySevenZip { get; set; }

        /// <summary>Entry paths listed by the archive tool (normalized with '/').</summary>
        public System.Collections.Generic.List<string> EntryNames { get; set; } =
            new System.Collections.Generic.List<string>();

        /// <summary>Failure detail when <see cref="IsArchive"/> is false.</summary>
        public string Error { get; set; }
    }

    /// <summary>
    /// Archive inspection/extraction that prefers the 7-Zip shipped with
    /// LaunchBox (<c>ThirdParty\7-Zip\7z.exe</c>).
    ///
    /// <see cref="ZipFile"/> cannot open the Zip64 "streaming" archives RomM
    /// produces for large folder games (the central-directory offset is 0), even
    /// though 7-Zip lists and extracts them. Using 7-Zip is therefore required
    /// for folder games, and a tolerant fallback keeps ordinary zips working on
    /// machines without it.
    /// </summary>
    public static class ArchiveTool
    {
        private static readonly object DiscoveryLock = new object();
        private static string _sevenZipPath;
        private static bool _sevenZipResolved;

        // Archive operations (listing, entry reads and extraction) must not
        // abort on a timeout: on weak machines or large/slow archives they can
        // legitimately take a long time. If a process is truly hung the user
        // can restart LaunchBox. Explicit overload timeouts remain available
        // for callers that need a bounded operation.
        private static readonly TimeSpan DefaultListTimeout = Timeout.InfiniteTimeSpan;
        private static readonly TimeSpan DefaultEntryReadTimeout = Timeout.InfiniteTimeSpan;
        private static readonly TimeSpan DefaultExtractTimeout = Timeout.InfiniteTimeSpan;
        private const string ConfigFileName = RommConstants.LaunchboxConfigFile;

        /// <summary>
        /// Locates a usable 7-Zip executable. Checks (in order): the environment
        /// variable <c>ROMM_7Z</c>, LaunchBox's bundled copy, PATH, and the two
        /// default install folders. Returns null when none exists.
        /// </summary>
        public static string FindSevenZip()
        {
            if (_sevenZipResolved)
                return _sevenZipPath;

            lock (DiscoveryLock)
            {
                if (_sevenZipResolved)
                    return _sevenZipPath;

                _sevenZipPath = DiscoverSevenZip();
                _sevenZipResolved = true;
                return _sevenZipPath;
            }
        }

        private static string DiscoverSevenZip()
        {
            var candidates = new List<string>();

            var fromEnv = Environment.GetEnvironmentVariable("ROMM_7Z");
            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);

            // Plugin folder: <LaunchBox>\Plugins\RomM LaunchBox Integration
            try
            {
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "ThirdParty", "7-Zip", "7z.exe")));
                candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "ThirdParty", "7-Zip", "7z.exe")));
            }
            catch
            {
            }

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrWhiteSpace(programFiles))
                candidates.Add(Path.Combine(programFiles, "7-Zip", "7z.exe"));
            if (!string.IsNullOrWhiteSpace(programFilesX86))
                candidates.Add(Path.Combine(programFilesX86, "7-Zip", "7z.exe"));

            foreach (var candidate in candidates)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                }
            }

            // Last resort: rely on PATH.
            return "7z.exe";
        }

        /// <summary>
        /// Inspects an archive, preferring 7-Zip and falling back to
        /// <see cref="ZipFile"/> when 7-Zip is unavailable.
        /// Never throws.
        /// </summary>
        public static ArchiveProbe Probe(string path, TimeSpan? timeout = null)
        {
            var probe = new ArchiveProbe { Path = path };

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                probe.Error = "file not found";
                return probe;
            }

            var sevenZip = FindSevenZip();
            if (!string.IsNullOrWhiteSpace(sevenZip))
            {
                if (TryProbeWithSevenZip(sevenZip, path, timeout ?? DefaultListTimeout, probe))
                    return probe;
            }

            TryProbeWithDotNet(path, probe);
            return probe;
        }

        /// <summary>
        /// Normalizes a downloaded file that is still a legacy RomM bulk-download
        /// wrapper archive (<c>roms/&lt;platform&gt;/&lt;file&gt;</c>). Delegates
        /// to <see cref="WrapperArchiveRepair.Unwrap"/>; non-zip paths are
        /// returned untouched.
        /// </summary>
        public static WrapperRepairResult NormalizeLegacyWrapper(
            string path,
            string expectedInnerFileName = null,
            TimeSpan? timeout = null)
        {
            if (string.IsNullOrWhiteSpace(path)
                || !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return new WrapperRepairResult { OriginalPath = path };
            }

            return WrapperArchiveRepair.Unwrap(path, expectedInnerFileName, timeout);
        }

        /// <summary>
        /// Validates the archived <c>_launchbox.json</c> without extracting the
        /// game: reads the config straight from the archive, parses
        /// <see cref="LaunchBoxFolderGameConfig.DefaultFileName"/> and checks
        /// that the configured executable is actually present in the entry
        /// list. Throws <see cref="ArchiveIncompleteException"/> naming the
        /// missing executable so a server-side incomplete archive fails fast
        /// instead of extracting gigabytes only to fail at launch.
        /// </summary>
        public static void ValidateLaunchboxConfig(string archivePath, ArchiveProbe probe)
        {
            if (probe == null || !probe.IsArchive || !probe.HasLaunchboxConfig)
                return;

            var configEntry = SelectConfigEntry(probe.EntryNames);
            if (string.IsNullOrWhiteSpace(configEntry))
                configEntry = ConfigFileName;

            if (!TryReadArchiveEntryText(archivePath, configEntry, out var json, out var readError))
            {
                // Reading the entry is an optimization (fail fast before
                // extracting gigabytes). A timeout or local read failure is not
                // proof that the server archive is incomplete: skip validation
                // and let the extract/install pass make the final call.
                RommLogger.Log($"[Archive] {ConfigFileName} could not be read from '{archivePath}' ({readError}); skipping fail-fast validation");
                return;
            }

            if (string.IsNullOrWhiteSpace(json) || !LooksLikeValidConfigText(json))
                throw new ArchiveIncompleteException($"{ConfigFileName} is empty or unreadable (incomplete archive?)");

            LaunchBoxFolderGameConfig config;
            try
            {
                config = JsonConvert.DeserializeObject<LaunchBoxFolderGameConfig>(json);
            }
            catch (Exception ex)
            {
                throw new ArchiveIncompleteException($"{ConfigFileName} is invalid: {ex.Message}");
            }

            if (config == null)
                throw new ArchiveIncompleteException($"{ConfigFileName} is invalid (empty configuration)");

            if (string.IsNullOrWhiteSpace(config.DefaultFileName))
                return;

            var expected = NormalizeEntryName(config.DefaultFileName).TrimStart('/');
            while (expected.StartsWith("./", StringComparison.Ordinal))
                expected = expected.Substring(2);

            if (expected.Length == 0)
                return;

            var configDir = GetDirectoryPart(NormalizeEntryName(configEntry));
            var candidate = configDir.Length > 0 ? configDir + "/" + expected : expected;

            var found = probe.EntryNames != null && probe.EntryNames.Any(name =>
            {
                var normalized = NormalizeEntryName(name).Trim('/');
                return string.Equals(normalized, candidate, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalized, expected, StringComparison.OrdinalIgnoreCase)
                    || normalized.EndsWith("/" + candidate, StringComparison.OrdinalIgnoreCase)
                    || normalized.EndsWith("/" + expected, StringComparison.OrdinalIgnoreCase);
            });

            if (!found)
            {
                throw new ArchiveIncompleteException(
                    $"archive is incomplete: {ConfigFileName} points to missing executable '{config.DefaultFileName}'",
                    config.DefaultFileName);
            }
        }

        /// <summary>
        /// Reads a text entry from an archive without extracting game data.
        /// Uses <see cref="ZipFile"/> first and falls back to 7-Zip for Zip64
        /// streaming archives. Never throws.
        /// </summary>
        public static bool TryReadArchiveEntryText(
            string archivePath,
            string entryPath,
            out string text,
            out string error,
            TimeSpan? timeout = null)
        {
            text = null;
            error = null;

            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            {
                error = "archive not found";
                return false;
            }

            var normalizedEntry = NormalizeEntryName(entryPath);

            try
            {
                using (var archive = ZipFile.OpenRead(archivePath))
                {
                    var entry = archive.Entries.FirstOrDefault(
                        e => string.Equals(NormalizeEntryName(e.FullName), normalizedEntry, StringComparison.OrdinalIgnoreCase));

                    if (entry != null)
                    {
                        if (entry.Length > 16 * 1024 * 1024)
                        {
                            error = "entry too large";
                            return false;
                        }

                        using (var stream = entry.Open())
                        using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                        {
                            text = reader.ReadToEnd();
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            var sevenZip = FindSevenZip();
            if (string.IsNullOrWhiteSpace(sevenZip))
                return false;

            var tempDir = Path.Combine(Path.GetTempPath(), "romm_archive_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                var args = $"e -y -bd -o\"{tempDir}\" \"{archivePath}\" \"{normalizedEntry}\"";
                var result = RunProcess(sevenZip, args, timeout ?? DefaultEntryReadTimeout);
                if (result.TimedOut)
                {
                    error = "timed out reading archive entry";
                    return false;
                }

                var extracted = Directory.EnumerateFiles(tempDir, "*", SearchOption.AllDirectories)
                    .FirstOrDefault(p => string.Equals(Path.GetFileName(p), Path.GetFileName(normalizedEntry), StringComparison.OrdinalIgnoreCase));

                if (extracted == null)
                {
                    if (string.IsNullOrWhiteSpace(error))
                        error = FirstNonEmpty(result.StdErr, result.StdOut) ?? "entry not found";
                    return false;
                }

                text = File.ReadAllText(extracted);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                if (string.IsNullOrWhiteSpace(error))
                    error = ex.Message;
                return false;
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static bool LooksLikeValidConfigText(string json)
        {
            return !string.IsNullOrWhiteSpace(json) && json.Length < 16 * 1024 * 1024;
        }

        private static string SelectConfigEntry(IEnumerable<string> entryNames)
        {
            if (entryNames == null)
                return null;

            return entryNames
                .Where(EndsWithConfig)
                .OrderBy(n => CountSegments(n))
                .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private static string NormalizeEntryName(string entry)
        {
            return (entry ?? "").Replace('\\', '/');
        }

        private static string GetDirectoryPart(string normalizedPath)
        {
            if (string.IsNullOrEmpty(normalizedPath))
                return "";
            var index = normalizedPath.LastIndexOf('/');
            return index > 0 ? normalizedPath.Substring(0, index) : "";
        }

        private static bool IsSameArchivePath(string entry, string path)
        {
            try
            {
                var a = entry.Replace('\\', '/');
                var b = Path.GetFullPath(path).Replace('\\', '/');
                if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                    return true;
                return string.Equals(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Extracts <paramref name="archivePath"/> and publishes the folder that
        /// contains <c>_launchbox.json</c> as <paramref name="extractDir"/>.
        /// Returns false (with <paramref name="error"/>) on any failure.
        /// </summary>
        public static bool TryExtractGameFolder(
            string archivePath,
            string extractDir,
            out string error,
            TimeSpan? timeout = null)
        {
            error = null;

            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            {
                error = "archive not found";
                return false;
            }

            if (string.IsNullOrWhiteSpace(extractDir))
            {
                error = "extract directory not specified";
                return false;
            }

            var parent = Path.GetDirectoryName(Path.GetFullPath(extractDir));
            if (!string.IsNullOrEmpty(parent))
                RommArchiveHelper.EnsureWritableDirectory(parent);

            var stagingDir = extractDir + "._tmp_" + Guid.NewGuid().ToString("N");

            try
            {
                Directory.CreateDirectory(stagingDir);

                var extracted = TryExtract(archivePath, stagingDir, timeout ?? DefaultExtractTimeout, out var extractError);
                if (!extracted)
                {
                    error = extractError ?? "extraction failed";
                    return false;
                }

                var configPath = FindLaunchboxConfig(stagingDir);
                if (configPath == null)
                {
                    error = $"{ConfigFileName} not found after extracting archive";
                    return false;
                }

                if (!LooksLikeValidConfig(configPath))
                {
                    error = $"{ConfigFileName} is empty or unreadable (incomplete archive?)";
                    return false;
                }

                var gameRoot = Path.GetDirectoryName(Path.GetFullPath(configPath));
                if (string.IsNullOrWhiteSpace(gameRoot))
                {
                    error = "could not resolve extracted game folder";
                    return false;
                }

                // A previous failed attempt may have left a folder behind; the
                // install pass is single-flight, so replacing it is safe.
                if (Directory.Exists(extractDir) && !RommArchiveHelper.DeleteDirectoryRobust(extractDir))
                {
                    error = $"could not clear existing folder '{extractDir}' (locked?)";
                    return false;
                }

                if (PathEquals(gameRoot, stagingDir))
                {
                    Directory.Move(stagingDir, extractDir);
                }
                else
                {
                    // Publish only the real game folder (the config's folder),
                    // dropping the roms/<platform>/<game> wrapper levels.
                    Directory.Move(gameRoot, extractDir);
                }

                if (!File.Exists(Path.Combine(extractDir, ConfigFileName)))
                {
                    error = $"{ConfigFileName} not found at the published folder root";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                RommLogger.LogError($"[Archive] Failed to extract '{archivePath}' into '{extractDir}': {ex.Message}");
                return false;
            }
            finally
            {
                if (Directory.Exists(stagingDir))
                    RommArchiveHelper.DeleteDirectoryRobust(stagingDir);
            }
        }

        private static bool TryProbeWithSevenZip(string sevenZip, string path, TimeSpan timeout, ArchiveProbe probe)
        {
            try
            {
                var args = $"l -slt -ba -bd \"{path}\"";
                var result = RunProcess(sevenZip, args, timeout);
                if (result.ExitCode < 0 || result.TimedOut)
                    return false;

                var entryCount = 0;
                var hasConfig = false;
                var entryNames = new List<string>();

                var lines = result.StdOut.Split('\n');
                var start = 0;
                for (var i = 0; i < lines.Length; i++)
                {
                    var candidate = lines[i].TrimEnd('\r').Trim();
                    if (candidate.Length >= 3 && candidate.All(c => c == '-'))
                    {
                        start = i + 1;
                        break;
                    }
                }

                for (var i = start; i < lines.Length; i++)
                {
                    var line = lines[i].TrimEnd('\r');
                    if (!line.StartsWith("Path = ", StringComparison.Ordinal))
                        continue;

                    var entry = line.Substring("Path = ".Length).Trim();
                    if (string.IsNullOrEmpty(entry))
                        continue;

                    // Without a separator some 7-Zip builds print the archive's own
                    // metadata block first; never count it as an entry.
                    if (start == 0 && entryCount == 0 && IsSameArchivePath(entry, path))
                        continue;

                    entryNames.Add(NormalizeEntryName(entry));
                    entryCount++;
                    if (EndsWithConfig(entry))
                        hasConfig = true;
                }

                if (entryCount == 0)
                    return false;

                probe.IsArchive = true;
                probe.EntryCount = entryCount;
                probe.HasLaunchboxConfig = hasConfig;
                probe.EntryNames = entryNames;
                probe.ListedBySevenZip = true;
                probe.Error = null;
                return true;
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[Archive] 7-Zip probe failed for '{path}': {ex.Message}");
                return false;
            }
        }

        private static void TryProbeWithDotNet(string path, ArchiveProbe probe)
        {
            try
            {
                using (var archive = ZipFile.OpenRead(path))
                {
                    var count = 0;
                    var hasConfig = false;
                    var entryNames = new List<string>();
                    foreach (var entry in archive.Entries)
                    {
                        count++;
                        entryNames.Add(NormalizeEntryName(entry.FullName));
                        if (EndsWithConfig(entry.FullName))
                            hasConfig = true;
                    }

                    if (count == 0)
                    {
                        probe.Error = "archive has no entries";
                        return;
                    }

                    probe.IsArchive = true;
                    probe.EntryCount = count;
                    probe.HasLaunchboxConfig = hasConfig;
                    probe.EntryNames = entryNames;
                    probe.ListedBySevenZip = false;
                }
            }
            catch (InvalidDataException ex)
            {
                probe.Error = ex.Message;
            }
            catch (IOException ex)
            {
                probe.Error = ex.Message;
            }
            catch (UnauthorizedAccessException ex)
            {
                probe.Error = ex.Message;
            }
            catch (Exception ex)
            {
                probe.Error = ex.Message;
            }
        }

        /// <summary>
        /// Extracts an archive into an existing or new directory, preferring
        /// 7-Zip with a <see cref="ZipFile"/> fallback. Caller owns cleanup of
        /// <paramref name="destination"/>. Used by legacy wrapper-archive repair.
        /// </summary>
        public static bool TryExtractArchive(
            string archivePath,
            string destination,
            out string error,
            TimeSpan? timeout = null)
        {
            error = null;

            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            {
                error = "archive not found";
                return false;
            }

            if (string.IsNullOrWhiteSpace(destination))
            {
                error = "destination not specified";
                return false;
            }

            try
            {
                Directory.CreateDirectory(destination);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }

            return TryExtract(archivePath, destination, timeout ?? DefaultExtractTimeout, out error);
        }

        private static bool TryExtract(string archivePath, string destination, TimeSpan timeout, out string error)
        {
            error = null;
            var sevenZip = FindSevenZip();

            if (!string.IsNullOrWhiteSpace(sevenZip))
            {
                try
                {
                    var args = $"x -y -bd -o\"{destination}\" \"{archivePath}\"";
                    var result = RunProcess(sevenZip, args, timeout);
                    if (result.TimedOut)
                    {
                        error = "extraction timed out";
                        return false;
                    }

                    // 7-Zip returns 0 (ok) or 1 (warnings). Exit code 2 is a
                    // fatal extraction error: even if some files were written,
                    // accepting it can hide a missing _launchbox.json and
                    // misclassify a local extraction failure as a server-side
                    // incomplete archive.
                    if (result.ExitCode == 0 || result.ExitCode == 1)
                    {
                        return true;
                    }

                    var detail = FirstNonEmpty(result.StdErr, result.StdOut);
                    if (!string.IsNullOrWhiteSpace(detail))
                    {
                        detail = detail.Trim();
                        if (detail.Length > 500)
                            detail = detail.Substring(0, 500);
                    }

                    error = string.IsNullOrWhiteSpace(detail)
                        ? $"7-Zip exited with code {result.ExitCode}"
                        : $"7-Zip exited with code {result.ExitCode}: {detail}";
                    return false;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    RommLogger.LogError($"[Archive] 7-Zip extraction failed for '{archivePath}': {ex.Message}");
                    return false;
                }
            }

            try
            {
                ZipFile.ExtractToDirectory(archivePath, destination);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                RommLogger.LogError($"[Archive] .NET extraction failed for '{archivePath}': {ex.Message}");
                return false;
            }
        }

        private static readonly string[] CorruptionSignatures =
        {
            "CRC Failed",
            "Data Error",
            "Headers Error",
            "Unexpected end of data",
            "Unconfirmed start of archive",
            "Can not open the file as archive",
            "Cannot open the file as archive",
            "There are data after the end of archive",
            "Is not archive",
        };

        public static bool LooksLikeCorruption(string error)
        {
            if (string.IsNullOrWhiteSpace(error))
                return false;

            foreach (var signature in CorruptionSignatures)
            {
                if (error.IndexOf(signature, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return error.IndexOf("CRC", StringComparison.OrdinalIgnoreCase) >= 0
                && error.IndexOf("invalid", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool TryTestArchive(string archivePath, out string error, TimeSpan? timeout = null)
        {
            error = null;

            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            {
                error = "archive not found";
                return false;
            }

            var sevenZip = FindSevenZip();
            if (!string.IsNullOrWhiteSpace(sevenZip))
            {
                try
                {
                    var result = RunProcess(sevenZip, $"t -bd \"{archivePath}\"", timeout ?? DefaultExtractTimeout);
                    if (result.TimedOut)
                    {
                        error = "integrity test timed out";
                        return false;
                    }

                    if (result.ExitCode == 0 || result.ExitCode == 1)
                        return true;

                    var detail = FirstNonEmpty(result.StdErr, result.StdOut);
                    if (!string.IsNullOrWhiteSpace(detail))
                    {
                        detail = detail.Trim();
                        if (detail.Length > 500)
                            detail = detail.Substring(0, 500);
                    }

                    error = string.IsNullOrWhiteSpace(detail)
                        ? $"7-Zip test exited with code {result.ExitCode}"
                        : $"7-Zip test exited with code {result.ExitCode}: {detail}";
                    return false;
                }
                catch (Exception ex)
                {
                    RommLogger.LogError($"[Archive] 7-Zip test could not run for '{archivePath}': {ex.Message}; falling back to .NET");
                }
            }

            try
            {
                var buffer = new byte[81920];
                using (var archive = ZipFile.OpenRead(archivePath))
                {
                    foreach (var entry in archive.Entries)
                    {
                        using (var stream = entry.Open())
                        {
                            while (stream.Read(buffer, 0, buffer.Length) > 0)
                            {
                            }
                        }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Finds the shallowest <c>_launchbox.json</c> under a directory. Returns
        /// null when absent or when the directory cannot be enumerated.
        /// </summary>
        public static string FindLaunchboxConfig(string rootDir)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
                return null;

            try
            {
                return Directory.EnumerateFiles(rootDir, ConfigFileName, SearchOption.AllDirectories)
                    .Where(p => string.Equals(Path.GetFileName(p), ConfigFileName, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => CountSegments(p) - CountSegments(rootDir))
                    .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[Archive] Failed to search for {ConfigFileName} under '{rootDir}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// True when <paramref name="path"/> exists and looks like a real
        /// <c>_launchbox.json</c> (non-empty and not absurdly large).
        /// </summary>
        public static bool LooksLikeValidConfig(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return false;
                var length = new FileInfo(path).Length;
                return length > 0 && length < 16 * 1024 * 1024;
            }
            catch
            {
                return false;
            }
        }

        private static bool EndsWithConfig(string entry)
        {
            if (string.IsNullOrWhiteSpace(entry))
                return false;
            var normalized = entry.Replace('\\', '/').TrimEnd('/');
            var name = normalized.Substring(normalized.LastIndexOf('/') + 1);
            return string.Equals(name, ConfigFileName, StringComparison.OrdinalIgnoreCase);
        }

        private static int CountSegments(string path)
        {
            return (path ?? "").Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).Length;
        }

        private static bool PathEquals(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd('\\', '/'),
                    Path.GetFullPath(b).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string FirstNonEmpty(string a, string b)
        {
            if (!string.IsNullOrWhiteSpace(a)) return a;
            if (!string.IsNullOrWhiteSpace(b)) return b;
            return null;
        }

        private sealed class ProcessResult
        {
            public int ExitCode;
            public bool TimedOut;
            public string StdOut;
            public string StdErr;
        }

        private static ProcessResult RunProcess(string fileName, string arguments, TimeSpan timeout)
        {
            var result = new ProcessResult { ExitCode = -1, StdOut = "", StdErr = "" };

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using (var process = new Process { StartInfo = psi })
            {
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();

                process.OutputDataReceived += (s, e) =>
                {
                    if (e.Data != null) stdout.AppendLine(e.Data);
                };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data != null) stderr.AppendLine(e.Data);
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var isInfiniteTimeout = timeout == Timeout.InfiniteTimeSpan
                    || timeout == TimeSpan.MaxValue
                    || timeout.TotalMilliseconds < 0;

                if (isInfiniteTimeout)
                {
                    // Wait indefinitely: extraction/listing of large archives on
                    // slow disks or weak CPUs must be allowed to finish.
                    process.WaitForExit();
                }
                else
                {
                    var timeoutMs = (int)Math.Min(int.MaxValue, Math.Max(1, timeout.TotalMilliseconds));
                    if (!process.WaitForExit(timeoutMs))
                    {
                        result.TimedOut = true;
                        try { process.Kill(); } catch { }
                        try { process.WaitForExit(5000); } catch { }
                    }
                }

                // Flush the async readers before reading the buffers.
                try { process.WaitForExit(); } catch { }

                result.StdOut = stdout.ToString();
                result.StdErr = stderr.ToString();
                result.ExitCode = result.TimedOut ? -1 : process.ExitCode;
                return result;
            }
        }
    }
}
