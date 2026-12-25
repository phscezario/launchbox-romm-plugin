using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;

namespace RommPlugin.Core.Services
{
    /// <summary>
    /// Input for a manual orphan cleanup. The caller supplies the queue and the
    /// installed records so the planner can protect anything still useful.
    /// </summary>
    public sealed class OrphanCleanupOptions
    {
        /// <summary>ROMs root; nothing outside it is touched.</summary>
        public string RomsRoot { get; set; }

        /// <summary>Plugin folder (for download-state temp files).</summary>
        public string PluginFolder { get; set; }

        /// <summary>Current download queue (memory or persisted).</summary>
        public IEnumerable<DownloadItem> QueueItems { get; set; } = Enumerable.Empty<DownloadItem>();

        /// <summary>Installed-games records (active records are protected).</summary>
        public IEnumerable<InstalledGameRecord> InstalledRecords { get; set; } = Enumerable.Empty<InstalledGameRecord>();

        /// <summary>Age after which staging dirs / .part files count as stale.</summary>
        public TimeSpan? StaleAge { get; set; }

        /// <summary>
        /// When true (default), files belonging to Failed/Cancelled queue items
        /// that are not part of a valid install are treated as orphans. This is
        /// what removes a 20+ GB archive left behind by a failed install.
        /// </summary>
        public bool IncludeFailedDownloads { get; set; } = true;
    }

    /// <summary>A single path proposed for removal.</summary>
    public sealed class OrphanCleanupEntry
    {
        /// <summary>Absolute path.</summary>
        public string Path { get; set; }

        /// <summary>Short machine-readable reason (StagingDir, PartFile, FailedDownload, ...).</summary>
        public string Reason { get; set; }

        /// <summary>True when the path is a directory.</summary>
        public bool IsDirectory { get; set; }

        /// <summary>Size in bytes (best effort).</summary>
        public long Bytes { get; set; }

        /// <summary>Root the path belongs to (RomsRoot or PluginFolder).</summary>
        public string Root { get; set; }
    }

    /// <summary>
    /// Pure planning result for the orphan cleanup command.
    /// </summary>
    public sealed class OrphanCleanupPlan
    {
        /// <summary>Paths proposed for removal.</summary>
        public List<OrphanCleanupEntry> Entries { get; } = new List<OrphanCleanupEntry>();

        /// <summary>Total number of paths.</summary>
        public int TotalEntries => Entries.Count;

        /// <summary>Total bytes that would be freed.</summary>
        public long TotalBytes => Entries.Sum(e => e.Bytes);
    }

    /// <summary>
    /// Builds and executes the explicit "clean orphans" command. Unlike the
    /// scoped cleanup run after every install, this pass also removes files that
    /// belong to Failed/Cancelled queue items (a failed 22 GB download used to
    /// stay on disk forever). It never removes an active transfer, a waiting
    /// install, or a path referenced by an active installed-games record.
    /// </summary>
    public static class RommOrphanCleanupPlanner
    {
        /// <summary>Builds the removal plan without touching the disk.</summary>
        public static OrphanCleanupPlan Build(OrphanCleanupOptions options)
        {
            var plan = new OrphanCleanupPlan();
            if (options == null)
                return plan;

            var staleAge = options.StaleAge ?? RommOrphanCleanupService.DefaultStaleAge;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var protectedPaths = new List<string>();
            var failedArtifacts = new List<OrphanCleanupEntry>();

            foreach (var item in options.QueueItems ?? Enumerable.Empty<DownloadItem>())
            {
                if (item == null)
                    continue;

                if (IsActiveOrSuccessful(item.Status))
                {
                    AddProtected(protectedPaths, item.FilePath);
                    AddProtected(protectedPaths, item.PartFilePath);
                    AddProtected(protectedPaths, item.InstalledPath);
                }
                else if (item.Status == DownloadStatus.Failed || item.Status == DownloadStatus.Cancelled)
                {
                    AddFailedCandidate(failedArtifacts, options.RomsRoot, item.FilePath, "FailedDownload", false);
                    AddFailedCandidate(failedArtifacts, options.RomsRoot, item.InstalledPath, "FailedInstall", false);
                    AddFailedCandidate(failedArtifacts, options.RomsRoot, item.PartFilePath, "FailedPart", false);
                }
            }

            foreach (var record in options.InstalledRecords ?? Enumerable.Empty<InstalledGameRecord>())
            {
                if (record != null && !record.UninstalledAt.HasValue)
                    AddProtected(protectedPaths, record.InstalledPath);
            }

            // Staging directories left behind by interrupted extractions.
            foreach (var dir in SafeEnumerateDirectories(options.RomsRoot))
            {
                try
                {
                    var name = Path.GetFileName(dir);
                    if (!RommArchiveHelper.IsTempStagingDirName(name))
                        continue;
                    if (!IsStale(dir, staleAge))
                        continue;
                    AddEntry(plan, seen, dir, "StagingDir", true, options.RomsRoot);
                }
                catch
                {
                }
            }

            // Orphan .part files that no queue item owns (or owns but is dead).
            foreach (var part in SafeEnumerateFiles(options.RomsRoot, "*.part"))
            {
                try
                {
                    if (!IsStale(part, staleAge))
                        continue;
                    if (IsUnderAny(part, protectedPaths))
                        continue;
                    AddEntry(plan, seen, part, "PartFile", false, options.RomsRoot);
                }
                catch
                {
                }
            }

            // Abandoned plugin-owned temp state files.
            if (!string.IsNullOrWhiteSpace(options.PluginFolder) && Directory.Exists(options.PluginFolder))
            {
                string[] tmps;
                try
                {
                    tmps = Directory.GetFiles(options.PluginFolder, "download-state.*.tmp");
                }
                catch
                {
                    tmps = new string[0];
                }

                foreach (var tmp in tmps)
                {
                    try
                    {
                        if (!IsStale(tmp, staleAge))
                            continue;
                        AddEntry(plan, seen, tmp, "StateTemp", false, options.PluginFolder);
                    }
                    catch
                    {
                    }
                }
            }

            if (options.IncludeFailedDownloads)
            {
                foreach (var candidate in failedArtifacts)
                {
                    if (string.IsNullOrWhiteSpace(candidate.Path))
                        continue;
                    if (!PathExists(candidate.Path))
                        continue;
                    if (IsUnderAny(candidate.Path, protectedPaths))
                        continue;
                    AddEntry(
                        plan,
                        seen,
                        candidate.Path,
                        candidate.Reason,
                        Directory.Exists(candidate.Path),
                        options.RomsRoot);
                }
            }

            foreach (var entry in plan.Entries)
                entry.Bytes = SafeSize(entry.Path, entry.IsDirectory);

            return plan;
        }

        /// <summary>
        /// Builds the cleanup plan for a single game's explicit leftover
        /// artifacts only: files/parts referenced by that game's Failed or
        /// Cancelled queue rows. Global staging scans are deliberately excluded;
        /// active install records and active/successful queue paths are always
        /// protected.
        /// </summary>
        public static OrphanCleanupPlan BuildForGame(OrphanCleanupOptions options, int gameId)
        {
            var plan = new OrphanCleanupPlan();
            if (options == null)
                return plan;

            var protectedPaths = new List<string>();
            foreach (var item in options.QueueItems ?? Enumerable.Empty<DownloadItem>())
            {
                if (item == null)
                    continue;

                // Paths referenced by another game's row are never touched, even
                // when that other row is Failed/Cancelled: Verify acts only on
                // the selected game's own leftovers.
                if (item.GameId != gameId || IsActiveOrSuccessful(item.Status))
                {
                    AddProtected(protectedPaths, item.FilePath);
                    AddProtected(protectedPaths, item.PartFilePath);
                    AddProtected(protectedPaths, item.InstalledPath);
                }
            }

            foreach (var record in options.InstalledRecords ?? Enumerable.Empty<InstalledGameRecord>())
            {
                if (record != null && !record.UninstalledAt.HasValue)
                    AddProtected(protectedPaths, record.InstalledPath);
            }

            var candidates = new List<OrphanCleanupEntry>();
            foreach (var item in options.QueueItems ?? Enumerable.Empty<DownloadItem>())
            {
                if (item == null || item.GameId != gameId)
                    continue;
                if (item.Status != DownloadStatus.Failed && item.Status != DownloadStatus.Cancelled)
                    continue;

                AddFailedCandidate(candidates, options.RomsRoot, item.FilePath, "FailedDownload", false);
                AddFailedCandidate(candidates, options.RomsRoot, item.InstalledPath, "FailedInstall", false);
                AddFailedCandidate(candidates, options.RomsRoot, item.PartFilePath, "FailedPart", false);
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate.Path))
                    continue;
                if (!PathExists(candidate.Path))
                    continue;
                if (IsUnderAny(candidate.Path, protectedPaths))
                    continue;

                var isDirectory = !string.IsNullOrWhiteSpace(candidate.Path) && Directory.Exists(candidate.Path);
                AddEntry(plan, seen, candidate.Path, candidate.Reason, isDirectory, options.RomsRoot);
            }

            foreach (var entry in plan.Entries)
                entry.Bytes = SafeSize(entry.Path, entry.IsDirectory);

            return plan;
        }

        /// <summary>
        /// Executes a plan. In dry-run mode nothing is deleted; the result still
        /// lists the entries that would be removed.
        /// </summary>
        public static OrphanCleanupResult Execute(OrphanCleanupPlan plan, string romsRoot, string pluginFolder, bool dryRun)
        {
            var result = new OrphanCleanupResult();
            if (plan == null)
                return result;

            foreach (var entry in plan.Entries)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Path))
                    continue;

                var root = !string.IsNullOrWhiteSpace(entry.Root)
                    ? entry.Root
                    : (RommArchiveHelper.IsUnderRoot(romsRoot, entry.Path) ? romsRoot : pluginFolder);

                // Never escape the expected root.
                if (!RommArchiveHelper.IsUnderRoot(root, entry.Path))
                    continue;

                if (dryRun)
                {
                    result.Planned.Add(entry.Path);
                    result.BytesFreed += entry.Bytes;
                    continue;
                }

                var removed = entry.IsDirectory
                    ? RommArchiveHelper.DeleteDirectoryRobust(entry.Path)
                    : RommArchiveHelper.DeleteFileWithRetry(entry.Path);

                if (removed)
                {
                    result.Removed.Add(entry.Path);
                    result.BytesFreed += entry.Bytes;
                }
            }

            if (dryRun)
            {
                RommLogger.Log($"[Cleanup] Orphan dry-run: {result.Planned.Count} path(s), {result.BytesFreed} byte(s) would be freed");
            }
            else
            {
                RommLogger.Log($"[Cleanup] Orphan cleanup removed {result.TotalRemoved} path(s), {result.BytesFreed} byte(s) freed");
            }

            return result;
        }

        /// <summary>Builds and executes in one call.</summary>
        public static OrphanCleanupResult Clean(OrphanCleanupOptions options, bool dryRun)
        {
            var plan = Build(options);
            return Execute(plan, options?.RomsRoot, options?.PluginFolder, dryRun);
        }

        private static bool IsActiveOrSuccessful(DownloadStatus status)
        {
            return status == DownloadStatus.Pending
                || status == DownloadStatus.Downloading
                || status == DownloadStatus.Paused
                || status == DownloadStatus.Completed
                || status == DownloadStatus.WaitingInstall
                || status == DownloadStatus.WaitingUninstall
                || status == DownloadStatus.Installed;
        }

        private static void AddProtected(List<string> protectedPaths, string path)
        {
            var full = SafeFullPath(path);
            if (full != null)
                protectedPaths.Add(full);
        }

        private static void AddFailedCandidate(
            List<OrphanCleanupEntry> candidates,
            string romsRoot,
            string path,
            string reason,
            bool isDirectory)
        {
            var full = SafeFullPath(path);
            if (full == null)
                return;
            if (!string.IsNullOrWhiteSpace(romsRoot) && !RommArchiveHelper.IsUnderRoot(romsRoot, full))
                return;

            candidates.Add(new OrphanCleanupEntry
            {
                Path = full,
                Reason = reason,
                IsDirectory = isDirectory,
                Root = romsRoot,
            });
        }

        private static void AddEntry(
            OrphanCleanupPlan plan,
            HashSet<string> seen,
            string path,
            string reason,
            bool isDirectory,
            string root)
        {
            var full = SafeFullPath(path);
            if (full == null || !seen.Add(full))
                return;

            plan.Entries.Add(new OrphanCleanupEntry
            {
                Path = full,
                Reason = reason,
                IsDirectory = isDirectory,
                Root = root,
            });
        }

        /// <summary>
        /// True when the path is, is inside, or contains a protected path. The
        /// containment check keeps a directory candidate (for example a failed
        /// extraction folder) from deleting an active file nested inside it.
        /// </summary>
        private static bool IsUnderAny(string path, List<string> protectedPaths)
        {
            var full = SafeFullPath(path);
            if (full == null) return false;
            var trimmedFull = full.TrimEnd('\\', '/');

            foreach (var root in protectedPaths)
            {
                if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (full.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (root.StartsWith(trimmedFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool PathExists(string path)
        {
            try
            {
                return File.Exists(path) || Directory.Exists(path);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsStale(string path, TimeSpan staleAge)
        {
            try
            {
                DateTime stamp;
                if (Directory.Exists(path))
                    stamp = Directory.GetLastWriteTimeUtc(path);
                else if (File.Exists(path))
                    stamp = File.GetLastWriteTimeUtc(path);
                else
                    return false;
                return (DateTime.UtcNow - stamp) > staleAge;
            }
            catch
            {
                return false;
            }
        }

        private static long SafeSize(string path, bool isDirectory)
        {
            try
            {
                if (!isDirectory)
                    return new FileInfo(path).Length;

                long total = 0;
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(file).Length; } catch { }
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        private static string SafeFullPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return null;
            }
        }

        private static IEnumerable<string> SafeEnumerateDirectories(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return Enumerable.Empty<string>();
            try
            {
                return Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).ToArray();
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[Cleanup] Directory enumeration failed: {ex.Message}");
                return Enumerable.Empty<string>();
            }
        }

        private static IEnumerable<string> SafeEnumerateFiles(string root, string pattern)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return Enumerable.Empty<string>();
            try
            {
                return Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).ToArray();
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[Cleanup] File enumeration failed: {ex.Message}");
                return Enumerable.Empty<string>();
            }
        }
    }
}
