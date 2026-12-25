using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using RommPlugin.Core.Logging;

namespace RommPlugin.Core.Helpers
{
    /// <summary>
    /// Inspection result for a possible legacy RomM wrapper archive.
    /// </summary>
    public sealed class WrapperArchiveInfo
    {
        /// <summary>True when the file is a single-entry <c>roms/...</c> wrapper zip.</summary>
        public bool IsWrapper { get; set; }

        /// <summary>Full path of the wrapped entry inside the archive (forward slashes).</summary>
        public string EntryPath { get; set; }

        /// <summary>File name of the wrapped entry.</summary>
        public string InnerFileName { get; set; }

        /// <summary>Uncompressed size of the wrapped entry, when readable.</summary>
        public long EntryLength { get; set; }

        /// <summary>Failure reason when inspection could not confirm a wrapper.</summary>
        public string Error { get; set; }
    }

    /// <summary>
    /// Outcome of unwrapping a legacy wrapper archive.
    /// </summary>
    public sealed class WrapperRepairResult
    {
        /// <summary>True when the input was recognized as a legacy wrapper archive.</summary>
        public bool IsWrapper { get; set; }

        /// <summary>True when the wrapped file was published successfully.</summary>
        public bool Success { get; set; }

        /// <summary>Path of the wrapper that was inspected.</summary>
        public string OriginalPath { get; set; }

        /// <summary>Path of the real ROM/archive after a successful repair.</summary>
        public string FinalPath { get; set; }

        /// <summary>Failure reason when repair did not complete.</summary>
        public string Error { get; set; }
    }

    /// <summary>
    /// Detects and removes the single-entry <c>roms/&lt;platform&gt;/&lt;file&gt;</c>
    /// wrapper zip produced by RomM's bulk download endpoint
    /// (<c>/api/roms/download?rom_ids=</c>).
    ///
    /// Older plugin builds saved those bundles verbatim, leaving every
    /// single-file game double-zipped (and raw ISOs/CHDs wrapped in a zip with
    /// a <c>.zip</c> suffix). The per-game content endpoint now serves the raw
    /// file; this helper heals files already on disk without re-downloading.
    ///
    /// A file is only treated as a wrapper when it is a readable zip with
    /// exactly one file entry whose path starts with <c>roms/</c> and whose
    /// file name matches the game/outer name. The original file is only
    /// replaced or removed after the inner file was extracted and validated.
    /// Existing files at a rename destination are never overwritten.
    /// </summary>
    public static class WrapperArchiveRepair
    {
        private static readonly char[] DirectorySeparators = { '/', '\\' };

        /// <summary>
        /// Inspects <paramref name="path"/> and reports whether it is a legacy
        /// wrapper archive. Never throws and never modifies the file.
        /// </summary>
        public static WrapperArchiveInfo Inspect(string path, string expectedInnerFileName = null)
        {
            var info = new WrapperArchiveInfo();

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                info.Error = "file not found";
                return info;
            }

            try
            {
                using (var archive = ZipFile.OpenRead(path))
                {
                    ZipArchiveEntry single = null;
                    var count = 0;

                    foreach (var entry in archive.Entries)
                    {
                        var normalized = NormalizeEntryPath(entry.FullName);
                        if (string.IsNullOrEmpty(normalized) || normalized.EndsWith("/", StringComparison.Ordinal))
                            continue; // directory entry

                        count++;
                        if (count > 1)
                        {
                            info.Error = "archive has multiple file entries";
                            return info;
                        }

                        single = entry;
                    }

                    if (single == null)
                    {
                        info.Error = "archive has no file entries";
                        return info;
                    }

                    var entryPath = NormalizeEntryPath(single.FullName);
                    if (!entryPath.StartsWith("roms/", StringComparison.OrdinalIgnoreCase))
                    {
                        info.Error = "single entry is not under roms/";
                        return info;
                    }

                    var innerName = GetFileName(entryPath);
                    if (string.IsNullOrWhiteSpace(innerName))
                    {
                        info.Error = "entry has no file name";
                        return info;
                    }

                    var outerName = Path.GetFileName(path);
                    var outerStem = Path.GetFileNameWithoutExtension(path);

                    if (!string.IsNullOrWhiteSpace(expectedInnerFileName))
                    {
                        var expected = GetFileName(NormalizeEntryPath(expectedInnerFileName));
                        var matchesExpected = string.Equals(innerName, expected, StringComparison.OrdinalIgnoreCase);
                        var matchesOuter = string.Equals(innerName, outerName, StringComparison.OrdinalIgnoreCase);
                        var matchesStem = string.Equals(innerName, outerStem, StringComparison.OrdinalIgnoreCase);

                        if (!matchesExpected && !matchesOuter && !matchesStem)
                        {
                            info.Error = $"wrapped entry '{innerName}' does not match expected game file '{expected}'";
                            return info;
                        }
                    }

                    info.IsWrapper = true;
                    info.EntryPath = entryPath;
                    info.InnerFileName = innerName;
                    info.EntryLength = single.Length;
                    return info;
                }
            }
            catch (Exception ex)
            {
                // Non-zip files and unreadable archives are simply not wrappers.
                info.Error = ex.Message;
                return info;
            }
        }

        /// <summary>
        /// Unwraps <paramref name="path"/> when it is a legacy wrapper archive.
        /// Returns a result with <see cref="WrapperRepairResult.IsWrapper"/> false
        /// for ordinary files (untouched). On failure the original file and any
        /// existing destination are left untouched.
        /// </summary>
        public static WrapperRepairResult Unwrap(
            string path,
            string expectedInnerFileName = null,
            TimeSpan? timeout = null)
        {
            var result = new WrapperRepairResult { OriginalPath = path };

            var info = Inspect(path, expectedInnerFileName);
            if (!info.IsWrapper)
            {
                result.Error = info.Error;
                return result;
            }

            result.IsWrapper = true;
            string stagingDir = null;
            try
            {
                var fullPath = Path.GetFullPath(path);
                var dir = Path.GetDirectoryName(fullPath) ?? ".";
                var targetPath = Path.Combine(dir, info.InnerFileName);
                var samePath = string.Equals(
                    Path.GetFileName(fullPath),
                    info.InnerFileName,
                    StringComparison.OrdinalIgnoreCase);

                if (!samePath && (File.Exists(targetPath) || Directory.Exists(targetPath)))
                {
                    result.Error = $"target already exists: '{targetPath}'";
                    return result;
                }

                if (info.EntryLength > 0
                    && !HasFreeSpace(dir, info.EntryLength + 16L * 1024 * 1024, out var spaceError))
                {
                    result.Error = spaceError;
                    return result;
                }

                stagingDir = Path.Combine(dir, ".romm_unwrap_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stagingDir);
                var extractedPath = Path.Combine(stagingDir, info.InnerFileName);

                var extracted = TryExtractWithDotNet(fullPath, info.EntryPath, extractedPath)
                    || TryExtractWithSevenZip(fullPath, stagingDir, timeout, out extractedPath);

                if (!extracted || string.IsNullOrWhiteSpace(extractedPath) || !File.Exists(extractedPath))
                {
                    result.Error = "failed to extract the wrapped file";
                    return result;
                }

                var extractedLength = new FileInfo(extractedPath).Length;
                if (info.EntryLength > 0 && extractedLength != info.EntryLength)
                {
                    result.Error = $"extracted size mismatch ({extractedLength} != {info.EntryLength})";
                    return result;
                }

                if (extractedLength <= 0)
                {
                    result.Error = "extracted file is empty";
                    return result;
                }

                if (samePath)
                {
                    if (!TryReplaceFile(extractedPath, fullPath, out var replaceError))
                    {
                        result.Error = replaceError;
                        return result;
                    }
                }
                else
                {
                    if (File.Exists(targetPath) || Directory.Exists(targetPath))
                    {
                        result.Error = $"target already exists: '{targetPath}'";
                        return result;
                    }

                    if (!TryMoveFile(extractedPath, targetPath, out var moveError))
                    {
                        result.Error = moveError;
                        return result;
                    }

                    // The wrapper is redundant once the real file is in place.
                    if (!RommArchiveHelper.DeleteFileWithRetry(fullPath))
                    {
                        RommLogger.LogError($"[WrapperRepair] Unwrapped '{fullPath}' -> '{targetPath}' but could not delete the legacy wrapper");
                    }
                }

                result.Success = true;
                result.FinalPath = samePath ? fullPath : targetPath;
                return result;
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                RommLogger.LogError($"[WrapperRepair] Failed to unwrap '{path}': {ex.Message}");
                return result;
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(stagingDir))
                    RommArchiveHelper.DeleteDirectoryRobust(stagingDir);
            }
        }

        private static bool TryExtractWithDotNet(string archivePath, string entryPath, string destinationFile)
        {
            try
            {
                using (var archive = ZipFile.OpenRead(archivePath))
                {
                    var entry = archive.Entries.FirstOrDefault(
                        e => string.Equals(NormalizeEntryPath(e.FullName), entryPath, StringComparison.Ordinal));
                    if (entry == null)
                        return false;

                    using (var source = entry.Open())
                    using (var destination = new FileStream(destinationFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        source.CopyTo(destination, 1024 * 1024);
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[WrapperRepair] .NET extraction failed for '{archivePath}': {ex.Message}");
                try
                {
                    if (File.Exists(destinationFile))
                        File.Delete(destinationFile);
                }
                catch
                {
                }

                return false;
            }
        }

        private static bool TryExtractWithSevenZip(
            string archivePath,
            string stagingDir,
            TimeSpan? timeout,
            out string extractedPath)
        {
            extractedPath = null;

            try
            {
                // Clear anything the failed .NET attempt left so only 7-Zip's
                // output remains.
                foreach (var file in Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories).ToList())
                {
                    try { File.Delete(file); } catch { }
                }

                if (!ArchiveTool.TryExtractArchive(archivePath, stagingDir, out var error, timeout))
                {
                    RommLogger.LogError($"[WrapperRepair] 7-Zip extraction failed for '{archivePath}': {error}");
                    return false;
                }

                var files = Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories).ToList();
                if (files.Count == 0)
                    return false;

                // The wrapper holds one file; if 7-Zip reconstructed nested
                // directories, the single regular file is the entry.
                extractedPath = files[0];
                return true;
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[WrapperRepair] 7-Zip extraction error for '{archivePath}': {ex.Message}");
                return false;
            }
        }

        private static bool TryReplaceFile(string extractedPath, string targetPath, out string error)
        {
            error = null;

            try
            {
                File.Replace(extractedPath, targetPath, null);
                return true;
            }
            catch (Exception ex)
            {
                RommLogger.Log($"[WrapperRepair] File.Replace failed for '{targetPath}': {ex.Message}; trying backup/move fallback");
            }

            // Fallback: never delete the only good copy. Move the original
            // aside, publish the new file, then drop the backup; restore the
            // backup if publishing fails.
            string backupPath = null;
            try
            {
                if (File.Exists(targetPath))
                {
                    backupPath = targetPath + ".romm_backup_" + Guid.NewGuid().ToString("N");
                    File.Move(targetPath, backupPath);
                }

                File.Move(extractedPath, targetPath);

                if (backupPath != null)
                {
                    try { File.Delete(backupPath); } catch { }
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (backupPath != null && File.Exists(backupPath))
                {
                    try
                    {
                        if (File.Exists(targetPath))
                            File.Delete(targetPath);
                        File.Move(backupPath, targetPath);
                    }
                    catch (Exception restoreEx)
                    {
                        RommLogger.LogError(
                            $"[WrapperRepair] Could not restore backup for '{targetPath}': {restoreEx.Message} (backup: '{backupPath}')");
                    }
                }

                return false;
            }
        }

        private static bool TryMoveFile(string sourcePath, string targetPath, out string error)
        {
            error = null;
            try
            {
                File.Move(sourcePath, targetPath);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool HasFreeSpace(string directory, long requiredBytes, out string error)
        {
            error = null;
            if (requiredBytes <= 0) return true;

            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(directory));
                if (string.IsNullOrWhiteSpace(root))
                    return true;

                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                    return true;

                if (drive.AvailableFreeSpace < requiredBytes)
                {
                    error = $"not enough free space on '{root}' (need {requiredBytes / (1024.0 * 1024 * 1024):F2} GB, available {drive.AvailableFreeSpace / (1024.0 * 1024 * 1024):F2} GB)";
                    return false;
                }
            }
            catch
            {
                // Unknown/unmounted paths are left to the extraction itself.
            }

            return true;
        }

        private static string NormalizeEntryPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "";
            return path.Replace('\\', '/').TrimStart('/');
        }

        private static string GetFileName(string normalizedPath)
        {
            if (string.IsNullOrEmpty(normalizedPath))
                return "";
            var parts = normalizedPath.Split(DirectorySeparators, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? "" : parts[parts.Length - 1];
        }
    }
}
