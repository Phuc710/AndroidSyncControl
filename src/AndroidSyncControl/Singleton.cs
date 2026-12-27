using System;
using System.IO;
using System.Text.Json;
using AndroidSyncControl.DataClass;
using AndroidSyncControl.Infrastructure;
using AndroidSyncControl.Infrastructure.Host.Configuration;

namespace AndroidSyncControl
{
    /// <summary>
    /// Thread-safe application UI/gateway settings holder backed by L1.10 <see cref="AtomicConfigStore{T}"/>
    /// under <see cref="AppPaths.AppSettingsFile"/> (%LOCALAPPDATA%\AndroidSyncControl\config\setting.json).
    /// Eliminates legacy writes to Program Files and removes the TqkLibrary.WpfUi dependency.
    /// </summary>
    public sealed class AppSettingStore
    {
        private readonly AtomicConfigStore<SettingData> _store;
        private readonly object _gate = new();

        public SettingData Setting { get; private set; }

        public AppSettingStore(string configPath, string? legacyFallbackPath = null)
        {
            string dir = Path.GetDirectoryName(configPath) ?? AppPaths.ConfigDir;
            Directory.CreateDirectory(dir);

            _store = new AtomicConfigStore<SettingData>(configPath, expectedSchemaVersion: 1);
            Setting = LoadOrMigrate(configPath, legacyFallbackPath);
        }

        private SettingData LoadOrMigrate(string primaryPath, string? legacyFallbackPath)
        {
            if (File.Exists(primaryPath))
            {
                var loaded = _store.LoadWithRecovery();
                if (loaded.Value is not null)
                    return loaded.Value;
            }

            if (!string.IsNullOrWhiteSpace(legacyFallbackPath) && File.Exists(legacyFallbackPath))
            {
                try
                {
                    var migrated = JsonSerializer.Deserialize<SettingData>(
                        File.ReadAllText(legacyFallbackPath),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (migrated is not null)
                    {
                        _store.Save(migrated);
                        return migrated;
                    }
                }
                catch
                {
                    // Fall through to clean defaults if legacy file is unreadable
                }
            }

            return new SettingData();
        }

        public void Save()
        {
            lock (_gate)
            {
                Setting ??= new SettingData();
                _store.Save(Setting);
            }
        }
    }

    internal static class Singleton
    {
        internal static string ExeDir => AppPaths.AppDir;

        private static readonly Lazy<AppSettingStore> _setting = new(() =>
            new AppSettingStore(
                AppPaths.AppSettingsFile,
                Path.Combine(AppPaths.AppDir, "setting.json")));

        internal static AppSettingStore Setting => _setting.Value;
    }
}
