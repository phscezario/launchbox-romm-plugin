using RommPlugin.Core.Models;

namespace RommPlugin.Core.Services
{
    /// <summary>
    /// Implemented by long-lived services that cache settings (server URL,
    /// credentials, ROMs path). The Settings dialog invokes
    /// <see cref="ApplySettings"/> after saving so changes take effect
    /// immediately without restarting LaunchBox.
    /// </summary>
    public interface IRuntimeSettingsConsumer
    {
        /// <summary>
        /// Re-applies the saved plugin settings to the running service.
        /// </summary>
        /// <param name="settings">The freshly loaded settings.</param>
        void ApplySettings(RommPluginSettings settings);
    }
}
