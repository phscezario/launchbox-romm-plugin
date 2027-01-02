using RommPlugin.Core.Helpers;

namespace RommPlugin.Core.Decisions
{
    /// <summary>
    /// Decides whether a finished download may be released to the install pass.
    ///
    /// The check must be tolerant to the Zip64 "streaming" archives RomM
    /// generates for large folder games, which <see cref="System.IO.Compression.ZipFile"/>
    /// cannot open but 7-Zip can. Treating those as corrupt caused multi-gigabyte
    /// re-download loops. A file that no listed tool can read is still rejected
    /// immediately so it never reaches the installer as "Installing".
    ///
    /// Non-zip content (single ROM files, ISOs) is never probed here.
    /// </summary>
    public static class DownloadArchiveDecider
    {
        /// <summary>
        /// True when the completed file can be handed to the install pass.
        /// </summary>
        /// <param name="finalPath">Destination the download was moved to.</param>
        /// <param name="isZipContent">Whether the transferred bytes start with a zip local file header.</param>
        public static bool IsReleasable(string finalPath, bool isZipContent)
        {
            return IsReleasable(finalPath, isZipContent, false, out _);
        }

        public static bool IsReleasable(string finalPath, bool isZipContent, bool wasResumed, out string error)
        {
            error = null;
            if (!isZipContent) return true;

            var probe = ArchiveTool.Probe(finalPath);
            if (!probe.IsArchive)
            {
                error = probe.Error;
                return false;
            }

            if (!wasResumed) return true;

            return ArchiveTool.TryTestArchive(finalPath, out error);
        }
    }
}
