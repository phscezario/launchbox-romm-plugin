using RommPlugin.Core.Decisions;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class DownloadEndpointTests
    {
        [Fact]
        public void ForGame_UsesPerGameContentEndpoint_SoSingleFilesArriveRaw()
        {
            var url = DownloadEndpoint.ForGame(10, "acedrive.zip");

            Assert.Equal("/api/roms/10/content/acedrive.zip", url);
            Assert.DoesNotContain("rom_ids=", url);
        }

        [Fact]
        public void ForGame_EscapesSpacesAndSpecialCharactersInFileName()
        {
            var url = DownloadEndpoint.ForGame(3731, "Bomberman 64 - The Second Attack! (U) [!].zip");

            Assert.Equal(
                "/api/roms/3731/content/Bomberman%2064%20-%20The%20Second%20Attack%21%20%28U%29%20%5B%21%5D.zip",
                url);
        }

        [Fact]
        public void ForGame_KeepsExtensionlessFolderGameNameAsSinglePathSegment()
        {
            var url = DownloadEndpoint.ForGame(8201, "Uncharted - Golden Abyss");

            Assert.Equal("/api/roms/8201/content/Uncharted%20-%20Golden%20Abyss", url);
        }

        [Fact]
        public void ForGame_FallsBackToBulkEndpoint_WhenFileNameIsMissing()
        {
            Assert.Equal("/api/roms/download?rom_ids=10", DownloadEndpoint.ForGame(10, null));
            Assert.Equal("/api/roms/download?rom_ids=10", DownloadEndpoint.ForGame(10, "  "));
        }
    }
}
