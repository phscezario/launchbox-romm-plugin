using System;
using System.IO;
using Newtonsoft.Json;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Logging;
using RommPlugin.Core.Models;

namespace RommPlugin.Core.Storage
{
    /// <summary>
    /// Handles loading and saving of plugin settings to/from the settings.json file.
    /// Automatically encrypts and decrypts sensitive credentials (Password, ClientApiToken).
    /// </summary>
    public static class RommPluginStorage
    {
        /// <summary>
        /// Loads the plugin settings from disk, decrypting credentials as needed.
        /// Returns default settings if the file doesn't exist or cannot be read.
        /// </summary>
        /// <returns>The deserialized <see cref="RommPluginSettings"/> instance.</returns>
        public static RommPluginSettings Load()
        {
            return LoadFrom(RommPaths.SettingsFile);
        }

        /// <summary>
        /// Loads the plugin settings from a specific file. Test seam for isolated
        /// settings round-trips without touching the live settings.json.
        /// </summary>
        internal static RommPluginSettings LoadFrom(string settingsFile)
        {
            try
            {
                if (!File.Exists(settingsFile))
                    return new RommPluginSettings();

                var json = File.ReadAllText(settingsFile);
                var settings = JsonConvert.DeserializeObject<RommPluginSettings>(json) ?? new RommPluginSettings();

                if (!string.IsNullOrEmpty(settings.Password) && SecureCredentialStorage.IsEncrypted(settings.Password))
                    settings.Password = SecureCredentialStorage.Decrypt(settings.Password);

                if (!string.IsNullOrEmpty(settings.ClientApiToken) && SecureCredentialStorage.IsEncrypted(settings.ClientApiToken))
                    settings.ClientApiToken = SecureCredentialStorage.Decrypt(settings.ClientApiToken);

                return settings;
            }
            catch
            {
                return new RommPluginSettings();
            }
        }

        /// <summary>
        /// Saves the plugin settings to disk, encrypting sensitive credentials before writing.
        /// Uses atomic file write via <see cref="SafeFileWriter"/> to prevent corruption.
        /// </summary>
        /// <param name="settings">The settings to save.</param>
        public static void Save(RommPluginSettings settings)
        {
            SaveTo(RommPaths.SettingsFile, settings);
        }

        /// <summary>
        /// Saves the plugin settings to a specific file, encrypting sensitive
        /// credentials before writing. Copies every property via JSON so new
        /// settings can never be silently dropped by a hand-written clone.
        /// </summary>
        internal static void SaveTo(string settingsFile, RommPluginSettings settings)
        {
            try
            {
                if (settings == null)
                    return;

                // Full round-trip clone: every current and future public setting
                // is preserved without maintaining a manual field list here.
                var clone = JsonConvert.DeserializeObject<RommPluginSettings>(
                    JsonConvert.SerializeObject(settings)) ?? new RommPluginSettings();

                if (!string.IsNullOrEmpty(clone.Password))
                    clone.Password = SecureCredentialStorage.Encrypt(clone.Password);

                if (!string.IsNullOrEmpty(clone.ClientApiToken))
                    clone.ClientApiToken = SecureCredentialStorage.Encrypt(clone.ClientApiToken);

                var json = JsonConvert.SerializeObject(clone, Formatting.Indented);
                SafeFileWriter.WriteAllText(settingsFile, json);
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"Failed to save settings: {ex.Message}");
            }
        }
    }
}
