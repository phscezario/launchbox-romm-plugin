using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using RommPlugin.Core.Models;
using RommPlugin.Core.Services;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class DownloadQueueServiceSettingsTests : IDisposable
    {
        private readonly string _root;

        public DownloadQueueServiceSettingsTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "queue_settings_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        [Fact]
        public void ApplySettings_UpdatesRomsPathForNewlyEnqueuedGames()
        {
            var oldRoms = Path.Combine(_root, "OldRoms");
            var newRoms = Path.Combine(_root, "NewRoms");
            using (var service = new DownloadQueueService(
                Path.Combine(_root, "download-state.json"),
                oldRoms,
                "http://127.0.0.1:9/",
                5,
                autoRetryTransient: false))
            {
                service.ApplySettings(new RommPluginSettings
                {
                    RommBaseUrl = "http://127.0.0.1:9/",
                    RomsPath = newRoms,
                    Username = "user",
                    Password = "pass"
                });

                service.Enqueue(1, "Game", "game.zip", "PS1");

                var item = service.Items.Single(i => i.GameId == 1);
                Assert.StartsWith(Path.GetFullPath(newRoms), item.FilePath, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(Path.GetFullPath(oldRoms), item.FilePath, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public void ApplySettings_UpdatesHttpBaseUrlAndAuthentication()
        {
            using (var service = new DownloadQueueService(
                Path.Combine(_root, "download-state.json"),
                Path.Combine(_root, "Roms"),
                "http://127.0.0.1:9/",
                5,
                autoRetryTransient: false))
            {
                service.ApplySettings(new RommPluginSettings
                {
                    RommBaseUrl = "http://new-host:9000",
                    RomsPath = Path.Combine(_root, "Roms"),
                    Username = "alice",
                    Password = "secret"
                });

                var basicHttp = GetHttpClient(service);
                Assert.Equal(new Uri("http://new-host:9000"), basicHttp.BaseAddress);
                var basicHeader = basicHttp.DefaultRequestHeaders.Authorization;
                Assert.Equal("Basic", basicHeader.Scheme);
                Assert.Equal(
                    "alice:secret",
                    Encoding.UTF8.GetString(Convert.FromBase64String(basicHeader.Parameter)));

                service.ApplySettings(new RommPluginSettings
                {
                    RommBaseUrl = "http://other-host:7777/",
                    RomsPath = Path.Combine(_root, "Roms"),
                    ClientApiToken = "token-123",
                    Username = "alice",
                    Password = "secret"
                });

                var bearerHttp = GetHttpClient(service);
                Assert.Equal(new Uri("http://other-host:7777/"), bearerHttp.BaseAddress);
                var bearerHeader = bearerHttp.DefaultRequestHeaders.Authorization;
                Assert.Equal("Bearer", bearerHeader.Scheme);
                Assert.Equal("token-123", bearerHeader.Parameter);
            }
        }

        private static HttpClient GetHttpClient(DownloadQueueService service)
        {
            var field = typeof(DownloadQueueService).GetField(
                "_http", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            return (HttpClient)field.GetValue(service);
        }
    }
}
