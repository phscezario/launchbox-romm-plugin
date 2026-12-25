using System;
using System.Collections.Generic;
using RommPlugin.Core.Constants;

namespace RommPlugin.Core.Decisions
{
    /// <summary>
    /// One entry of a LaunchBox playlist filter, reduced to what the legacy
    /// playlist detection needs.
    /// </summary>
    public sealed class PlaylistFilterInfo
    {
        public PlaylistFilterInfo(string fieldKey, string comparisonTypeKey)
        {
            FieldKey = fieldKey;
            ComparisonTypeKey = comparisonTypeKey;
        }

        public string FieldKey { get; }

        public string ComparisonTypeKey { get; }
    }

    /// <summary>
    /// Rules for identifying the automated "Installed" / "Installed Games"
    /// playlists created by older plugin versions. Playlist generation was
    /// removed, so the CLI uses these rules to delete the leftovers without
    /// touching playlists the user created.
    /// </summary>
    public static class LegacyPlaylistDecider
    {
        private const string InstalledFieldKey = "Installed";
        private const string IsTrueComparison = "IsTrue";

        /// <summary>
        /// True when the playlist is one of the plugin-generated installed
        /// playlists: it is named either "&lt;installed games playlist&gt;" or
        /// "RomM | &lt;category&gt; Installed", and filters LaunchBox games by
        /// <c>Installed IsTrue</c>.
        /// </summary>
        public static bool IsLegacyInstalledPlaylist(string playlistName, IEnumerable<PlaylistFilterInfo> filters)
        {
            if (string.IsNullOrWhiteSpace(playlistName))
                return false;

            var isAllInstalled = string.Equals(
                playlistName,
                RommConstants.InstalledGamesPlaylistName,
                StringComparison.Ordinal);

            var isCategoryInstalled =
                playlistName.StartsWith(RommConstants.PlatformPrefix, StringComparison.Ordinal)
                && playlistName.EndsWith(" Installed", StringComparison.Ordinal);

            if (!isAllInstalled && !isCategoryInstalled)
                return false;

            return HasInstalledTrueFilter(filters);
        }

        /// <summary>True when the filter set contains <c>Installed IsTrue</c>.</summary>
        public static bool HasInstalledTrueFilter(IEnumerable<PlaylistFilterInfo> filters)
        {
            if (filters == null)
                return false;

            foreach (var filter in filters)
            {
                if (filter == null)
                    continue;

                if (string.Equals(filter.FieldKey, InstalledFieldKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(filter.ComparisonTypeKey, IsTrueComparison, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True when a <c>Parent</c> entry of Parents.xml points to a legacy
        /// playlist and must be dropped. Platform/category entries are never
        /// touched. Besides explicitly deleted ids, dangling playlist links
        /// inside the RomM scope (the playlist XML is gone) are also removed.
        /// </summary>
        /// <param name="playlistId">Value of the entry's PlaylistId element.</param>
        /// <param name="platformName">Value of the entry's PlatformName element.</param>
        /// <param name="platformCategoryName">Value of the entry's PlatformCategoryName element.</param>
        /// <param name="parentCategory">Value of the entry's ParentPlatformCategoryName element.</param>
        /// <param name="deletedPlaylistIds">Ids of legacy playlists deleted in this run.</param>
        /// <param name="existingPlaylistIds">Ids still backed by a playlist XML on disk, or null when disk state is unknown.</param>
        public static bool ShouldRemoveLink(
            string playlistId,
            string platformName,
            string platformCategoryName,
            string parentCategory,
            ISet<string> deletedPlaylistIds,
            ISet<string> existingPlaylistIds)
        {
            if (string.IsNullOrEmpty(playlistId))
                return false;

            // Platforms and categories carry an empty PlaylistId; anything with
            // a platform or category name is not a playlist link.
            if (!string.IsNullOrEmpty(platformName) || !string.IsNullOrEmpty(platformCategoryName))
                return false;

            if (deletedPlaylistIds != null && deletedPlaylistIds.Contains(playlistId))
                return true;

            if (existingPlaylistIds == null)
                return false;

            var inRommScope = string.Equals(parentCategory, RommConstants.RootCategoryName, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(parentCategory)
                    && parentCategory.StartsWith(RommConstants.PlatformPrefix, StringComparison.Ordinal));

            if (!inRommScope)
                return false;

            return !existingPlaylistIds.Contains(playlistId);
        }
    }
}
