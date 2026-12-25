using System;

namespace RommPlugin.Core.Decisions
{
    /// <summary>
    /// Builds the RomM download URL for a single game.
    ///
    /// The bulk endpoint (<c>/api/roms/download?rom_ids=</c>) always returns
    /// a zip bundle whose entries include the <c>roms/&lt;fs_path&gt;/</c>
    /// prefix. Saving that bundle as the ROM produced double-zipped arcade
    /// sets and zip-wrapped ISOs that emulators cannot load. The per-game
    /// content endpoint serves single-file ROMs verbatim and only returns a
    /// zip for multi-file/folder games.
    /// </summary>
    public static class DownloadEndpoint
    {
        /// <summary>
        /// Full relative URL for downloading <paramref name="gameId"/>.
        /// Falls back to the bulk endpoint only when the file name is unknown.
        /// </summary>
        public static string ForGame(int gameId, string fsName)
        {
            if (string.IsNullOrWhiteSpace(fsName))
                return $"/api/roms/download?rom_ids={gameId}";

            return $"/api/roms/{gameId}/content/{Uri.EscapeDataString(fsName)}";
        }
    }
}
