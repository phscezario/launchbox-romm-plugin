using System;
using System.IO;
using Newtonsoft.Json;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Models;

namespace RommPlugin.Core.Decisions
{
    /// <summary>
    /// Decision logic for folder-type detection and install validation.
    ///
    /// RomM's <c>has_multiple_files</c> flag is not a reliable "folder game"
    /// signal (it is true for ordinary single-zip games such as PS1/Saturn/arcade
    /// sets), so folder-ness is derived from the server's file extension and the
    /// file name. A folder install is only valid when it carries
    /// <c>_launchbox.json</c>, which is the file the plugin uses to configure the
    /// LaunchBox entry.
    /// </summary>
    public static class InstallValidation
    {
        /// <summary>
        /// Whether a folder game install is usable: the folder exists and
        /// carries <c>_launchbox.json</c>, which only a completed extraction (or a
        /// deliberate folder sync) produces.
        /// </summary>
        public static bool IsFolderInstallValid(string installedPath)
        {
            if (string.IsNullOrWhiteSpace(installedPath)) return false;
            if (!Directory.Exists(installedPath)) return false;
            return File.Exists(Path.Combine(installedPath, Constants.RommConstants.LaunchboxConfigFile));
        }

        /// <summary>
        /// Whether a file game install is usable: the file exists, is not
        /// empty (a zero-byte leftover must never count as installed) and is
        /// not still a legacy single-entry wrapper archive.
        /// </summary>
        public static bool IsFileInstallValid(string installedPath)
        {
            if (string.IsNullOrWhiteSpace(installedPath)) return false;
            try
            {
                var info = new FileInfo(installedPath);
                if (!info.Exists || info.Length <= 0) return false;
                if (IsLegacyWrapperArchive(installedPath)) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True when the path is a zip that is still a single-entry
        /// <c>roms/&lt;platform&gt;/&lt;file&gt;</c> legacy wrapper archive.
        /// </summary>
        public static bool IsLegacyWrapperArchive(string installedPath)
        {
            if (string.IsNullOrWhiteSpace(installedPath)) return false;
            if (!installedPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                if (!File.Exists(installedPath)) return false;
                return WrapperArchiveRepair.Inspect(installedPath).IsWrapper;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Effective folder-type. An explicit extension (server metadata or the
        /// stored file name) is decisive: a <c>.zip</c>/ROM is a file even when a
        /// stale flag says folder. An extensionless name is a folder when the flag
        /// says so or when a valid folder with <c>_launchbox.json</c> exists.
        /// Never throws.
        /// </summary>
        public static bool IsFolderGameEffective(
            bool isFolderFlag,
            string romsPath,
            string remotePath,
            string fileName,
            string fsExtension = null)
        {
            if (!string.IsNullOrWhiteSpace(fsExtension)) return false;
            if (!string.IsNullOrWhiteSpace(fileName) && Path.HasExtension(fileName)) return false;
            if (isFolderFlag) return true;

            try
            {
                var folder = ResolveInstalledPath(romsPath, remotePath, fileName, true);
                return Directory.Exists(folder)
                    && File.Exists(Path.Combine(folder, Constants.RommConstants.LaunchboxConfigFile));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Resolves where a game must be installed, mirroring the install flow
        /// (folder games point at the extracted folder, file games at the file
        /// or its .zip). Pure path math, except the file-game branch prefers an
        /// existing file when present.
        /// </summary>
        public static string ResolveInstalledPath(string romsPath, string remotePath, string fileName, bool isFolderGame)
        {
            var localFile = Path.Combine(
                romsPath ?? "",
                Constants.RommConstants.RomsSubfolder,
                (remotePath ?? "").Replace("/", "\\"),
                fileName ?? "");

            if (isFolderGame)
            {
                return Path.Combine(
                    Path.GetDirectoryName(localFile),
                    Path.GetFileNameWithoutExtension(localFile));
            }

            if (File.Exists(localFile))
            {
                // A legacy wrapper whose inner file was already published
                // (e.g. game.chd.zip + game.chd) points at the real file.
                if (IsLegacyWrapperArchive(localFile))
                {
                    var info = WrapperArchiveRepair.Inspect(localFile);
                    if (!string.IsNullOrWhiteSpace(info.InnerFileName))
                    {
                        var innerPath = Path.Combine(
                            Path.GetDirectoryName(localFile) ?? "",
                            info.InnerFileName);
                        if (File.Exists(innerPath))
                            return innerPath;
                    }
                }

                return localFile;
            }
            if (File.Exists(localFile + ".zip"))
                return localFile + ".zip";
            return localFile;
        }

        /// <summary>
        /// Validates a persisted install path according to its layout. Unknown
        /// layouts fall back to "file exists or folder has a config".
        /// </summary>
        public static bool IsInstalledPathValid(string installedPath, GameLayout layout)
        {
            switch (layout)
            {
                case GameLayout.FolderGame:
                    return IsFolderInstallValid(installedPath);
                case GameLayout.RomFile:
                case GameLayout.RomArchive:
                    return IsFileInstallValid(installedPath);
                default:
                    return IsFolderInstallValid(installedPath) || IsFileInstallValid(installedPath);
            }
        }

        /// <summary>
        /// True when the persisted layout string names a file-based layout.
        /// </summary>
        public static bool IsFileLayout(string layout)
        {
            return string.Equals(layout, GameLayout.RomFile.ToString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(layout, GameLayout.RomArchive.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Resolves the LaunchBox <c>ApplicationPath</c> for a folder install from
        /// its <c>_launchbox.json</c>: the configured <c>DefaultFileName</c> when
        /// present, otherwise the folder itself. Never throws.
        /// </summary>
        public static string ResolveFolderApplicationPath(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
                return folder;

            try
            {
                var normalized = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var configPath = Path.Combine(normalized, Constants.RommConstants.LaunchboxConfigFile);
                if (File.Exists(configPath))
                {
                    var config = JsonConvert.DeserializeObject<LaunchBoxFolderGameConfig>(File.ReadAllText(configPath));
                    if (!string.IsNullOrWhiteSpace(config?.DefaultFileName))
                        return Path.GetFullPath(Path.Combine(normalized, config.DefaultFileName));
                }
            }
            catch
            {
                // Unreadable config: fall back to the folder below.
            }

            return Path.GetFullPath(folder);
        }

        /// <summary>
        /// Parses a persisted layout string, returning a matching enum or null.
        /// </summary>
        public static GameLayout? ParseLayout(string layout)
        {
            if (string.IsNullOrWhiteSpace(layout))
                return null;

            foreach (GameLayout value in Enum.GetValues(typeof(GameLayout)))
            {
                if (string.Equals(value.ToString(), layout, StringComparison.OrdinalIgnoreCase))
                    return value;
            }

            return null;
        }
    }
}
