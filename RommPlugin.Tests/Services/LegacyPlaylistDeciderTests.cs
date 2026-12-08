using System.Collections.Generic;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class LegacyPlaylistDeciderTests
    {
        private static List<PlaylistFilterInfo> InstalledFilter()
        {
            return new List<PlaylistFilterInfo>
            {
                new PlaylistFilterInfo("Installed", "IsTrue"),
                new PlaylistFilterInfo("Platform", "EqualTo"),
            };
        }

        [Fact]
        public void IsLegacyInstalledPlaylist_AllInstalledGames_ReturnsTrue()
        {
            Assert.True(LegacyPlaylistDecider.IsLegacyInstalledPlaylist(
                RommConstants.InstalledGamesPlaylistName, InstalledFilter()));
        }

        [Fact]
        public void IsLegacyInstalledPlaylist_CategoryInstalled_ReturnsTrue()
        {
            Assert.True(LegacyPlaylistDecider.IsLegacyInstalledPlaylist(
                "RomM | Handhelds Installed", InstalledFilter()));
        }

        [Fact]
        public void IsLegacyInstalledPlaylist_RealCategoryInstalledFile_ReturnsTrue()
        {
            Assert.True(LegacyPlaylistDecider.IsLegacyInstalledPlaylist(
                "RomM | Arcade Installed", InstalledFilter()));
        }

        [Fact]
        public void IsLegacyInstalledPlaylist_UserPlaylist_ReturnsFalse()
        {
            Assert.False(LegacyPlaylistDecider.IsLegacyInstalledPlaylist(
                "My Favorites", InstalledFilter()));
        }

        [Fact]
        public void IsLegacyInstalledPlaylist_PrefixedButNotInstalled_ReturnsFalse()
        {
            Assert.False(LegacyPlaylistDecider.IsLegacyInstalledPlaylist(
                "RomM | Arcade Highlights", InstalledFilter()));
        }

        [Fact]
        public void IsLegacyInstalledPlaylist_InstalledNameWithoutFilter_ReturnsFalse()
        {
            Assert.False(LegacyPlaylistDecider.IsLegacyInstalledPlaylist(
                "RomM | Handhelds Installed",
                new List<PlaylistFilterInfo> { new PlaylistFilterInfo("Platform", "EqualTo") }));
        }

        [Fact]
        public void IsLegacyInstalledPlaylist_NullName_ReturnsFalse()
        {
            Assert.False(LegacyPlaylistDecider.IsLegacyInstalledPlaylist(null, InstalledFilter()));
        }

        [Fact]
        public void IsLegacyInstalledPlaylist_FilterKeysAreCaseInsensitive()
        {
            var filters = new List<PlaylistFilterInfo>
            {
                new PlaylistFilterInfo("installed", "istrue"),
            };

            Assert.True(LegacyPlaylistDecider.IsLegacyInstalledPlaylist(
                "RomM | Consoles Installed", filters));
        }

        [Fact]
        public void HasInstalledTrueFilter_NullFilters_ReturnsFalse()
        {
            Assert.False(LegacyPlaylistDecider.HasInstalledTrueFilter(null));
        }

        [Fact]
        public void ShouldRemoveLink_DeletedPlaylist_ReturnsTrue()
        {
            Assert.True(LegacyPlaylistDecider.ShouldRemoveLink(
                "id-1", null, null, RommConstants.RootCategoryName,
                new HashSet<string> { "id-1" },
                new HashSet<string>()));
        }

        [Fact]
        public void ShouldRemoveLink_EmptyPlaylistId_ReturnsFalse()
        {
            Assert.False(LegacyPlaylistDecider.ShouldRemoveLink(
                null, null, null, RommConstants.RootCategoryName,
                new HashSet<string> { "id-1" },
                new HashSet<string>()));
        }

        [Fact]
        public void ShouldRemoveLink_PlatformOrCategoryEntry_ReturnsFalse()
        {
            Assert.False(LegacyPlaylistDecider.ShouldRemoveLink(
                "id-1", "RomM | Arcade", null, RommConstants.RootCategoryName,
                new HashSet<string> { "id-1" },
                new HashSet<string>()));

            Assert.False(LegacyPlaylistDecider.ShouldRemoveLink(
                "id-1", null, "RomM | Arcade", RommConstants.RootCategoryName,
                new HashSet<string> { "id-1" },
                new HashSet<string>()));
        }

        [Fact]
        public void ShouldRemoveLink_DanglingInsideRommRoot_ReturnsTrue()
        {
            Assert.True(LegacyPlaylistDecider.ShouldRemoveLink(
                "missing", null, null, RommConstants.RootCategoryName,
                new HashSet<string>(),
                new HashSet<string> { "other" }));
        }

        [Fact]
        public void ShouldRemoveLink_DanglingInsideRommCategory_ReturnsTrue()
        {
            Assert.True(LegacyPlaylistDecider.ShouldRemoveLink(
                "missing", null, null, "RomM | Handhelds",
                new HashSet<string>(),
                new HashSet<string> { "other" }));
        }

        [Fact]
        public void ShouldRemoveLink_DanglingOutsideRomm_ReturnsFalse()
        {
            Assert.False(LegacyPlaylistDecider.ShouldRemoveLink(
                "missing", null, null, "Windows",
                new HashSet<string>(),
                new HashSet<string> { "other" }));
        }

        [Fact]
        public void ShouldRemoveLink_ExistingPlaylist_ReturnsFalse()
        {
            Assert.False(LegacyPlaylistDecider.ShouldRemoveLink(
                "id-1", null, null, RommConstants.RootCategoryName,
                new HashSet<string>(),
                new HashSet<string> { "id-1" }));
        }

        [Fact]
        public void ShouldRemoveLink_UnknownDiskState_OnlyRemovesDeletedIds()
        {
            Assert.True(LegacyPlaylistDecider.ShouldRemoveLink(
                "id-1", null, null, RommConstants.RootCategoryName,
                new HashSet<string> { "id-1" },
                null));

            Assert.False(LegacyPlaylistDecider.ShouldRemoveLink(
                "missing", null, null, RommConstants.RootCategoryName,
                new HashSet<string>(),
                null));
        }
    }
}
