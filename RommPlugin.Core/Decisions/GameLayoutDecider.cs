using System;
using System.IO;

namespace RommPlugin.Core.Decisions
{
    /// <summary>
    /// How a RomM game is laid out on disk once downloaded.
    /// </summary>
    public enum GameLayout
    {
        /// <summary>A single ROM/ISO file kept exactly as downloaded.</summary>
        RomFile,

        /// <summary>A zip archive kept as a zip (arcade/PS1/Saturn sets, etc.).</summary>
        RomArchive,

        /// <summary>An archive containing <c>_launchbox.json</c>; extracted and configured.</summary>
        FolderGame,

        /// <summary>A server-side folder game shipped without <c>_launchbox.json</c>.</summary>
        NeedsConfig,
    }

    /// <summary>
    /// Canonical layout rules for RomM games.
    ///
    /// The plugin only unpacks and configures a game when the downloaded archive
    /// contains <c>_launchbox.json</c> (the file that tells LaunchBox which
    /// executable to run and which additional applications/DLCs exist). Without
    /// it the archive is kept untouched, because guessing an executable is what
    /// produced broken installs and "falsely installed" games.
    ///
    /// Folder-ness on the server is derived from <c>fs_extension</c>/<c>fs_name</c>
    /// (no extension = folder), never from <c>has_multiple_files</c>: RomM reports
    /// that flag as true for ordinary single-zip games (PS1, Saturn, arcade).
    /// </summary>
    public static class GameLayoutDecider
    {
        private static readonly string[] ArchiveExtensions =
        {
            ".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz"
        };

        /// <summary>
        /// True when the RomM entry is a folder on the server: it has no
        /// extension in <c>fs_extension</c> and no extension in <c>fs_name</c>.
        /// </summary>
        public static bool IsServerFolderGame(string fsName, string fsExtension)
        {
            if (!string.IsNullOrWhiteSpace(fsExtension))
                return false;
            if (string.IsNullOrWhiteSpace(fsName))
                return false;

            return !Path.HasExtension(fsName);
        }

        /// <summary>
        /// True when the name carries an archive extension. Used to override a
        /// stale folder flag left behind by older plugin versions.
        /// </summary>
        public static bool HasArchiveExtension(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return false;

            var ext = Path.GetExtension(fileName);
            if (string.IsNullOrWhiteSpace(ext))
                return false;

            foreach (var candidate in ArchiveExtensions)
            {
                if (string.Equals(ext, candidate, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Decides the layout from the downloaded content and the server metadata.
        /// </summary>
        /// <param name="isZip">The downloaded bytes are a zip archive.</param>
        /// <param name="hasLaunchboxConfig">The archive contains <c>_launchbox.json</c>.</param>
        /// <param name="serverFolderGame">The RomM entry is a folder on the server.</param>
        /// <param name="fileName">The RomM file name (custom field), for stale-flag heuristics.</param>
        public static GameLayout Decide(bool isZip, bool hasLaunchboxConfig, bool serverFolderGame, string fileName)
        {
            if (!isZip)
                return GameLayout.RomFile;

            if (hasLaunchboxConfig)
                return GameLayout.FolderGame;

            // An archive name is decisive even when an old sync stamped the game
            // as a folder (the 121 PS1/Saturn/arcade zips). Keep the zip intact.
            if (HasArchiveExtension(fileName))
                return GameLayout.RomArchive;

            if (serverFolderGame)
                return GameLayout.NeedsConfig;

            return GameLayout.RomArchive;
        }

        /// <summary>True when this layout requires unpacking and configuring.</summary>
        public static bool RequiresExtraction(GameLayout layout)
        {
            return layout == GameLayout.FolderGame;
        }

        /// <summary>True when the game points LaunchBox at a downloaded file/archive.</summary>
        public static bool IsFileBased(GameLayout layout)
        {
            return layout == GameLayout.RomFile || layout == GameLayout.RomArchive;
        }
    }
}
