using System.Threading;

namespace RommPlugin.UI.Helpers
{
    /// <summary>
    /// Single shared gate for installation maintenance actions (global Fix
    /// Installation and per-game Verify Installation). A second click while a
    /// pass is running is rejected instead of overlapping state/XML writes.
    /// </summary>
    internal static class InstallationMaintenanceGate
    {
        private static int _running;

        /// <summary>Returns true when this caller acquired the gate.</summary>
        public static bool TryEnter()
        {
            return Interlocked.CompareExchange(ref _running, 1, 0) == 0;
        }

        /// <summary>Releases the gate.</summary>
        public static void Exit()
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }
}
