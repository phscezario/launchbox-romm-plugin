using System;
using System.Windows.Forms;
using RommPlugin.Core.Locale;
using RommPlugin.Core.Logging;
using RommPlugin.UI.Forms;
using RommPlugin.UI.Helpers;
using Unbroken.LaunchBox.Plugins;

namespace RommPlugin.MenuItems.Buttons
{
    /// <summary>
    /// LaunchBox menu entry for the global "Fix Installation" maintenance
    /// flow: repairs installed records/wrappers/XMLs/flags and removes orphans
    /// in a single preview/confirmation pass.
    /// </summary>
    public class RommFixInstallationMenuItem : RommMenuItem, ISystemMenuItemPlugin
    {
        /// <inheritdoc/>
        public override string Caption =>
            LocaleManager.GetOrDefault("menu.fix_installation", "RomM: Fix Installation");

        /// <inheritdoc/>
        public override void OnSelected()
        {
            try
            {
                FixInstallationAction.RunInteractive();
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[RommPlugin] FixInstallation menu error: {ex}");
                using (var form = new ConfirmForm(ex.Message))
                {
                    form.ShowDialog();
                }
            }
        }
    }
}
