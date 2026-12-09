using RommPlugin.Core.Decisions;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class GameLayoutDeciderTests
    {
        [Fact]
        public void NonZip_IsRomFile()
        {
            Assert.Equal(
                GameLayout.RomFile,
                GameLayoutDecider.Decide(false, false, false, "game.iso"));
        }

        [Fact]
        public void ZipWithConfig_IsFolderGame()
        {
            Assert.Equal(
                GameLayout.FolderGame,
                GameLayoutDecider.Decide(true, true, true, "Drakengard 3.zip"));
        }

        [Fact]
        public void ZipWithoutConfig_WithZipName_IsRomArchive()
        {
            // This is the 121 PS1/Saturn/arcade zips older versions wrongly
            // stamped as folder games via has_multiple_files.
            Assert.Equal(
                GameLayout.RomArchive,
                GameLayoutDecider.Decide(true, false, true, "Final Fantasy VII.zip"));
        }

        [Fact]
        public void ZipWithoutConfig_ExtensionlessServerFolder_NeedsConfig()
        {
            Assert.Equal(
                GameLayout.NeedsConfig,
                GameLayoutDecider.Decide(true, false, true, "Drakengard 3"));
        }

        [Fact]
        public void ZipWithoutConfig_UnknownName_IsRomArchive()
        {
            Assert.Equal(
                GameLayout.RomArchive,
                GameLayoutDecider.Decide(true, false, false, "game.bin"));
        }

        [Theory]
        [InlineData("Drakengard 3", "", true)]
        [InlineData("game.zip", "", false)]
        [InlineData("game", "zip", false)]
        [InlineData("", "", false)]
        [InlineData(null, null, false)]
        public void IsServerFolderGame_UsesExtensionNotHasMultipleFiles(
            string fsName, string fsExtension, bool expected)
        {
            Assert.Equal(expected, GameLayoutDecider.IsServerFolderGame(fsName, fsExtension));
        }

        [Theory]
        [InlineData("game.zip", true)]
        [InlineData("game.7z", true)]
        [InlineData("game.iso", false)]
        [InlineData("game", false)]
        [InlineData(null, false)]
        public void HasArchiveExtension_MatchesArchivesOnly(string name, bool expected)
        {
            Assert.Equal(expected, GameLayoutDecider.HasArchiveExtension(name));
        }

        [Fact]
        public void OnlyFolderGame_RequiresExtraction()
        {
            Assert.True(GameLayoutDecider.RequiresExtraction(GameLayout.FolderGame));
            Assert.False(GameLayoutDecider.RequiresExtraction(GameLayout.RomArchive));
            Assert.False(GameLayoutDecider.RequiresExtraction(GameLayout.RomFile));
            Assert.False(GameLayoutDecider.RequiresExtraction(GameLayout.NeedsConfig));
        }
    }
}
