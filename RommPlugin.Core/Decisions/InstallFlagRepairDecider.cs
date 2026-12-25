using System;
using System.IO;
using RommPlugin.Core.Models;

namespace RommPlugin.Core.Decisions
{
    /// <summary>
    /// Decision of the installed-flags repair for a single record.
    /// </summary>
    public sealed class InstallFlagRepairDecision
    {
        /// <summary>Whether the LaunchBox game fields need to be rewritten.</summary>
        public bool RepairFields { get; set; }

        /// <summary>Whether ApplicationPath must be reset to the record's InstalledPath.</summary>
        public bool UpdateApplicationPath { get; set; }

        /// <summary>Whether the game files are gone and a re-download must be queued.</summary>
        public bool RequeueDownload { get; set; }

        /// <summary>Whether any action is required at all.</summary>
        public bool NeedsAction => RepairFields || RequeueDownload;
    }

    /// <summary>
    /// Pure decision logic for reconciling an installed-games record with the
    /// LaunchBox-side fields (ApplicationPath / Installed flag). UI-agnostic and
    /// free of LaunchBox types so it can be unit tested.
    /// </summary>
    public static class InstallFlagRepairDecider
    {
        /// <summary>
        /// Decides what (if anything) must be done for <paramref name="record"/>.
        /// </summary>
        /// <param name="record">The installed-games record (active ones only are actionable).</param>
        /// <param name="currentAppPath">The LaunchBox game's current ApplicationPath (may be null).</param>
        /// <param name="currentInstalled">The LaunchBox game's current Installed flag.</param>
        /// <param name="layout">Persisted layout, when known (older records have none).</param>
        public static InstallFlagRepairDecision Decide(
            InstalledGameRecord record,
            string currentAppPath,
            bool? currentInstalled,
            GameLayout? layout = null,
            string expectedApplicationPath = null)
        {
            var decision = new InstallFlagRepairDecision();

            if (record == null || record.UninstalledAt.HasValue)
                return decision;

            if (!InstalledPathValid(record.InstalledPath, layout))
            {
                // Files are gone: re-queue the download. The record is left in
                // place on purpose — the uninstall flow (and only it) owns
                // dropping records, so automatic repair can never make a game
                // vanish from the Game Manager while a transfer is in progress.
                decision.RequeueDownload = true;
                return decision;
            }

            var installedFlag = currentInstalled == true;
            var appPathPresent = !string.IsNullOrWhiteSpace(currentAppPath);
            var expectedKnown = !string.IsNullOrWhiteSpace(expectedApplicationPath);
            var appPathMatches = expectedKnown
                ? appPathPresent && PathsEqual(currentAppPath, expectedApplicationPath)
                : appPathPresent && (File.Exists(currentAppPath) || Directory.Exists(currentAppPath));

            if (!installedFlag || !appPathMatches)
            {
                decision.RepairFields = true;
                decision.UpdateApplicationPath = !appPathMatches;
            }

            return decision;
        }

        private static bool InstalledPathValid(string installedPath, GameLayout? layout)
        {
            if (string.IsNullOrWhiteSpace(installedPath))
                return false;

            if (layout.HasValue)
                return InstallValidation.IsInstalledPathValid(installedPath, layout.Value);

            if (Directory.Exists(installedPath))
                return InstallValidation.IsFolderInstallValid(installedPath);

            return InstallValidation.IsFileInstallValid(installedPath);
        }

        private static bool PathsEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;

            try
            {
                return string.Equals(
                    Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
