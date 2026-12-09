using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Logging;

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

        private static readonly TimeSpan DefaultListTimeout = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan DefaultExtractTimeout = TimeSpan.FromHours(12);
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
                    error = $"archive does not contain {ConfigFileName}";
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

                foreach (var raw in result.StdOut.Split('\n'))
                {
                    var line = raw.TrimEnd('\r');
                    if (!line.StartsWith("Path = ", StringComparison.Ordinal))
                        continue;

                    entryCount++;
                    var entry = line.Substring("Path = ".Length).Trim();
                    if (EndsWithConfig(entry))
                        hasConfig = true;
                }

                if (entryCount == 0)
                    return false;

                probe.IsArchive = true;
                probe.EntryCount = entryCount;
                probe.HasLaunchboxConfig = hasConfig;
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
                    foreach (var entry in archive.Entries)
                    {
                        count++;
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

                    // 7-Zip returns 0 (ok) or 1 (warnings). Exit code 2 can still
                    // have produced usable files for a truncated archive, so the
                    // caller's config validation makes the final call.
                    if (result.ExitCode == 0 || result.ExitCode == 1
                        || Directory.EnumerateFileSystemEntries(destination).Any())
                    {
                        return true;
                    }

                    error = FirstNonEmpty(result.StdErr, result.StdOut) ?? $"7-Zip exited with code {result.ExitCode}";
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

                var timeoutMs = timeout == TimeSpan.MaxValue
                    ? int.MaxValue
                    : (int)Math.Min(int.MaxValue, Math.Max(1, timeout.TotalMilliseconds));

                if (!process.WaitForExit(timeoutMs))
                {
                    result.TimedOut = true;
                    try { process.Kill(); } catch { }
                    try { process.WaitForExit(5000); } catch { }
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
