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
                Profiles.Add(new DeviceProfile { Name = "Mặc định", Description = "Profile cơ bản" });
                Profiles.Add(new DeviceProfile { Name = "Shopee VN 4G", Description = "Profile chuyên chạy tài khoản Shopee qua 4G" });
                Profiles.Add(new DeviceProfile { Name = "Shopee Proxy US/SG", Description = "Profile chạy qua Proxy dân cư sạch" });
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
