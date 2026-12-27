using System;
using System.IO;
using AndroidSyncControl.DataClass;
using AndroidSyncControl.Infrastructure;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using Xunit;

namespace AndroidSyncControl.Tests
{
    public sealed class ConsolidationSsotTests
    {
        private static string FindRepoRoot()
        {
            string? current = Directory.GetCurrentDirectory();
            while (current != null && !File.Exists(Path.Combine(current, "AndroidSyncControl.sln")))
            {
                current = Directory.GetParent(current)?.FullName;
            }
            Assert.NotNull(current);
            return current!;
        }

        [Fact]
        public void AppSettingStore_SaveAndReload_UsesTransactionalAtomicEnvelope()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"asc_setting_ssot_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                string cfgPath = Path.Combine(tempDir, "setting.json");

                var store = new AppSettingStore(cfgPath);
                store.Setting.MaxFps = 45;
                store.Setting.GatewayBasePort = 9150;
                store.Setting.Theme = "Dark";
                store.Save();

                var rawVerifier = new AtomicConfigStore<SettingData>(cfgPath);
                Assert.True(rawVerifier.VerifyIntegrity());

                var reloaded = new AppSettingStore(cfgPath);
                Assert.Equal(45, reloaded.Setting.MaxFps);
                Assert.Equal(9150, reloaded.Setting.GatewayBasePort);
                Assert.Equal("Dark", reloaded.Setting.Theme);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void AppSettingStore_MigratesLegacyRawSettingJson_WithoutMutatingLegacyFile()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"asc_setting_mig_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                string legacyPath = Path.Combine(tempDir, "legacy_setting.json");
                string primaryPath = Path.Combine(tempDir, "config", "setting.json");

                const string legacyRaw = "{\"MaxFps\":24,\"GatewayBasePort\":9200,\"Theme\":\"Light\",\"Language\":\"vi\"}";
                File.WriteAllText(legacyPath, legacyRaw);

                var store = new AppSettingStore(primaryPath, legacyPath);
                Assert.Equal(24, store.Setting.MaxFps);
                Assert.Equal(9200, store.Setting.GatewayBasePort);
                Assert.Equal("Light", store.Setting.Theme);
                Assert.Equal("vi", store.Setting.Language);
                Assert.True(File.Exists(primaryPath));
                Assert.Equal(legacyRaw, File.ReadAllText(legacyPath));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void AppPaths_CanonicalConfigFiles_ResideStrictlyUnderLocalAppDataConfigDir()
        {
            Assert.StartsWith(AppPaths.ConfigDir, AppPaths.AppSettingsFile, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(AppPaths.ConfigDir, AppPaths.HostInfrastructureConfigFile, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(AppPaths.ConfigDir, AppPaths.ProxiesConfigFile, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(AppPaths.AppDir, AppPaths.AppSettingsFile, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void RepositoryStructure_EnforcesSingleSourceRootAndCleanProductionBoundary()
        {
            string repoRoot = FindRepoRoot();

            // 1. Single production source root: top-level parallel 'emulator/' app must not exist
            Assert.False(Directory.Exists(Path.Combine(repoRoot, "emulator")),
                "Parallel top-level 'emulator/' source/app root must not coexist with canonical 'src/'.");

            // 2. Non-production bypass/backup modules and dead wrappers must not exist inside production 'src/'
            string appSrc = Path.Combine(repoRoot, "src", "AndroidSyncControl");
            Assert.False(Directory.Exists(Path.Combine(appSrc, "Services", "Bypass")));
            Assert.False(Directory.Exists(Path.Combine(appSrc, "Services", "Backup")));
            Assert.False(Directory.Exists(Path.Combine(appSrc, "Services", "Profile")));
            Assert.False(File.Exists(Path.Combine(appSrc, "setting.json")));
            Assert.False(File.Exists(Path.Combine(appSrc, "UI", "Helpers", "ShopeeBypassService.cs")));
            Assert.False(File.Exists(Path.Combine(appSrc, "UI", "Controls", "ShopeeSidebar.xaml")));
            Assert.False(File.Exists(Path.Combine(appSrc, "UI", "Controls", "ScrcpyHwndHost.cs")));
            Assert.False(File.Exists(Path.Combine(appSrc, "UI", "ViewModels", "DeviceManagementViewModel.cs")));
        }
    }
}

