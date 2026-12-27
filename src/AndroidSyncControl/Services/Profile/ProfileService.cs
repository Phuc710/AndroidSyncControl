using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AndroidSyncControl.Services.Profile
{
    public class DeviceProfile
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Mặc định";
        public string Description { get; set; } = "Cấu hình chuẩn không dùng proxy";
        public string? PreferredProxyId { get; set; }
        public string? SsaidPattern { get; set; }
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    }

    public class ProfileService
    {
        private static readonly Lazy<ProfileService> _instance = new(() => new ProfileService());
        public static ProfileService Instance => _instance.Value;

        private readonly string _storagePath;
        public List<DeviceProfile> Profiles { get; } = new();

        public ProfileService()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(appData, "AndroidSyncControl");
            Directory.CreateDirectory(dir);
            _storagePath = Path.Combine(dir, "profiles.json");
            LoadProfiles();

            if (Profiles.Count == 0)
            {
                Profiles.Add(new DeviceProfile { Name = "Mặc định", Description = "Cấu hình chuẩn kết nối trực tiếp" });
                Profiles.Add(new DeviceProfile { Name = "4G Cellular", Description = "Cấu hình kết nối qua mạng di động 4G" });
                Profiles.Add(new DeviceProfile { Name = "Proxy Gateway", Description = "Cấu hình kết nối qua Local Proxy Gateway" });
                SaveProfiles();
            }
        }

        public void SaveProfiles()
        {
            try
            {
                string json = JsonSerializer.Serialize(Profiles, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_storagePath, json);
            }
            catch { }
        }

        public void LoadProfiles()
        {
            try
            {
                if (File.Exists(_storagePath))
                {
                    string json = File.ReadAllText(_storagePath);
                    var items = JsonSerializer.Deserialize<List<DeviceProfile>>(json);
                    if (items != null)
                    {
                        Profiles.Clear();
                        Profiles.AddRange(items);
                    }
                }
            }
            catch { }
        }
    }
}
