using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class LocaleCoverageTests
    {
        private static readonly string[] RequiredMaintenanceKeys =
        {
            "menu.fix_installation",
            "fix.button",
            "fix.no_roms_path",
            "fix.busy",
            "fix.active",
            "fix.nothing",
            "fix.confirm",
            "fix.done",
            "fix.error",
            "gm.verify_installation",
            "verify.busy",
            "verify.no_selection",
            "verify.active",
            "verify.confirm_cleanup",
            "verify.done",
            "verify.ok",
            "verify.fixed",
            "verify.cleanup_state_unreadable",
            "verify.failed",
            "verify.partial",
            "verify.error",
            "verify.generic_error",
        };

        private static readonly string[] RequiredCleanupKeys =
        {
            "settings.cleanup",
            "settings.cleanup_after_install",
            "settings.cleanup_on_startup",
            "settings.cleanup_after_sync",
            "settings.cleanup_hint",
        };

        private static readonly string[] RequiredInstallReliabilityKeys =
        {
            "dm.status.blocked",
            "dm.force_retry",
            "gm.confirm_force_retry",
            "progress.state_unreadable",
            "install.missing_executable",
        };

        [Theory]
        [InlineData("en.json")]
        [InlineData("pt-BR.json")]
        public void CleanupKeys_ExistInLocaleFile(string fileName)
        {
            var localesPath = FindLocalesPath();
            Assert.NotNull(localesPath);

            var path = Path.Combine(localesPath, fileName);
            Assert.True(File.Exists(path), $"Locale file not found: {path}");

            var locale = JsonConvert.DeserializeObject<LocaleFile>(File.ReadAllText(path));
            Assert.NotNull(locale?.Strings);

            foreach (var key in RequiredCleanupKeys.Concat(RequiredMaintenanceKeys))
            {
                Assert.True(
                    locale.Strings.ContainsKey(key) && !string.IsNullOrWhiteSpace(locale.Strings[key]),
                    $"{fileName} is missing locale key '{key}'");
            }
        }

        [Theory]
        [InlineData("en.json")]
        [InlineData("pt-BR.json")]
        public void InstallReliabilityKeys_ExistInLocaleFileWithSameKeySet(string fileName)
        {
            var localesPath = FindLocalesPath();
            Assert.NotNull(localesPath);

            var locale = JsonConvert.DeserializeObject<LocaleFile>(
                File.ReadAllText(Path.Combine(localesPath, fileName)));
            Assert.NotNull(locale?.Strings);

            foreach (var key in RequiredInstallReliabilityKeys)
            {
                Assert.True(
                    locale.Strings.ContainsKey(key) && !string.IsNullOrWhiteSpace(locale.Strings[key]),
                    $"{fileName} is missing locale key '{key}'");
            }

            var english = JsonConvert.DeserializeObject<LocaleFile>(
                File.ReadAllText(Path.Combine(localesPath, "en.json")));
            Assert.Equal(
                english.Strings.Keys.OrderBy(k => k, StringComparer.Ordinal),
                locale.Strings.Keys.OrderBy(k => k, StringComparer.Ordinal));
        }

        [Fact]
        public void InstallMissingExecutable_FormatsMissingName()
        {
            var localesPath = FindLocalesPath();
            Assert.NotNull(localesPath);
            var english = JsonConvert.DeserializeObject<LocaleFile>(
                File.ReadAllText(Path.Combine(localesPath, "en.json")));
            var pt = JsonConvert.DeserializeObject<LocaleFile>(
                File.ReadAllText(Path.Combine(localesPath, "pt-BR.json")));

            Assert.Contains("run.exe", string.Format(english.Strings["install.missing_executable"], "run.exe"));
            Assert.Contains("run.exe", string.Format(pt.Strings["install.missing_executable"], "run.exe"));
        }

        private static string FindLocalesPath()
        {
            var assemblyDir = Path.GetDirectoryName(typeof(LocaleCoverageTests).Assembly.Location);
            var candidates = new[]
            {
                Path.Combine(assemblyDir, "Locales"),
                Path.Combine(assemblyDir, "..", "..", "RommPlugin.Core", "Locales"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Locales"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "RommPlugin.Core", "Locales"),
            };

            foreach (var candidate in candidates)
            {
                var fullPath = Path.GetFullPath(candidate);
                if (Directory.Exists(fullPath) && File.Exists(Path.Combine(fullPath, "en.json")))
                    return fullPath;
            }

            return null;
        }

        private class LocaleFile
        {
            public Dictionary<string, string> Strings { get; set; }
        }
    }
}
