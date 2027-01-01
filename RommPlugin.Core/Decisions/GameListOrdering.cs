using System;
using System.Collections.Generic;
using System.Linq;
using RommPlugin.Core.Models;

namespace RommPlugin.Core.Decisions
{
    /// <summary>
    /// Pure display ordering for the Game Manager list, in fixed hierarchy:
    /// downloading/installing (and paused/failed/waiting-uninstall queue work)
    /// always sit at the top; pending downloads sit below them; games the user
    /// just uninstalled follow in their own group; installed and remaining rows
    /// come last. Rows inside each group are alphabetical by the displayed
    /// name, except the uninstalled group which is most recently uninstalled
    /// first. The game id is the deterministic final tie-breaker.
    /// </summary>
    public static class GameListOrdering
    {
        private static readonly HashSet<DownloadStatus> TopStatuses = new HashSet<DownloadStatus>
        {
            DownloadStatus.Downloading,
            DownloadStatus.Paused,
            DownloadStatus.Failed,
            DownloadStatus.WaitingInstall,
            DownloadStatus.WaitingUninstall,
        };

        /// <summary>
        /// True when the row is actively moving, installing or failed and
        /// therefore belongs on the top level of the list.
        /// </summary>
        public static bool IsTopPriority(GameManagerRow row)
        {
            if (row == null || row.QueueItem == null) return false;
            return TopStatuses.Contains(row.QueueItem.Status);
        }

        /// <summary>
        /// True when the row is waiting in the download queue. Pending rows sit
        /// directly below the top group and above uninstalled/installed rows.
        /// </summary>
        public static bool IsPending(GameManagerRow row)
        {
            if (row == null || row.QueueItem == null) return false;
            return row.QueueItem.Status == DownloadStatus.Pending;
        }

        /// <summary>
        /// True when the row is a soft-deleted install: no queue entry, only an
        /// installed record flagged as uninstalled. These sit directly below the
        /// moving/failed group, so a game the user just uninstalled stays visible
        /// instead of dissolving into the alphabetical list, with the retry
        /// action still one click away.
        /// </summary>
        public static bool IsUninstalled(GameManagerRow row)
        {
            if (row == null || row.QueueItem != null) return false;
            return row.Installed != null && row.Installed.UninstalledAt.HasValue;
        }

        /// <summary>
        /// Orders rows for display: downloading/installing first, then pending,
        /// then uninstalled (most recent first), then the rest; alphabetical by
        /// <see cref="GameManagerRow.SortName"/> inside the alphabetical groups.
        /// </summary>
        public static IList<GameManagerRow> Order(IEnumerable<GameManagerRow> rows)
        {
            if (rows == null) return new List<GameManagerRow>();

            return rows
                .Where(r => r != null)
                .OrderBy(Rank)
                .ThenByDescending(r => IsUninstalled(r) ? r.Installed.UninstalledAt : (DateTime?)null)
                .ThenBy(r => r.SortName ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(r => r.GameId)
                .ToList();
        }

        private static int Rank(GameManagerRow row)
        {
            if (IsTopPriority(row)) return 0;
            if (IsPending(row)) return 1;
            if (IsUninstalled(row)) return 2;
            return 3;
        }
    }
}
