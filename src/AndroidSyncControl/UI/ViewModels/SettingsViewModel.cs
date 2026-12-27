using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using AndroidSyncControl.DataClass;
using AndroidSyncControl.Services.Adb;
using AndroidSyncControl.Services.Proxy;

namespace AndroidSyncControl.UI.ViewModels
{
    public class SettingsViewModel : INotifyPropertyChanged
    {
        private string _adbPath = AndroidSyncControl.UI.Helpers.AndroidToolchain.AdbPath;
        private int _gatewayBasePort = 9000;
        private int _devicePollIntervalSeconds = 3;
        private int _proxyCheckIntervalMinutes = 5;
        private bool _autoFailover = true;
        private string _statusMessage = string.Empty;

        public string AdbPath
        {
            get => _adbPath;
            set { _adbPath = value; OnPropertyChanged(); }
        }

        public int GatewayBasePort
        {
            get => _gatewayBasePort;
            set { _gatewayBasePort = value; OnPropertyChanged(); }
        }

        public int DevicePollIntervalSeconds
        {
            get => _devicePollIntervalSeconds;
            set { _devicePollIntervalSeconds = value; OnPropertyChanged(); }
        }

        public int ProxyCheckIntervalMinutes
        {
            get => _proxyCheckIntervalMinutes;
            set { _proxyCheckIntervalMinutes = value; OnPropertyChanged(); }
        }

        public bool AutoFailover
        {
            get => _autoFailover;
            set { _autoFailover = value; OnPropertyChanged(); }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            set { _statusMessage = value; OnPropertyChanged(); }
        }

        public SettingsViewModel()
        {
            try
            {
                var setting = Singleton.Setting.Setting;
                if (setting != null)
                {
                    _gatewayBasePort = setting.GatewayBasePort > 1024 ? setting.GatewayBasePort : 9000;
                    _devicePollIntervalSeconds = setting.DevicePollIntervalMs > 0 ? setting.DevicePollIntervalMs / 1000 : 3;
                    _proxyCheckIntervalMinutes = setting.ProxyCheckIntervalMinutes > 0 ? setting.ProxyCheckIntervalMinutes : 5;
                }
            }
            catch { }

            _autoFailover = ProxyPoolService.Instance.AutoFailoverEnabled;
        }

        public void Save()
        {
            try
            {
                var setting = Singleton.Setting.Setting ?? new SettingData();
                setting.GatewayBasePort = GatewayBasePort;
                setting.DevicePollIntervalMs = DevicePollIntervalSeconds * 1000;
                setting.ProxyCheckIntervalMinutes = ProxyCheckIntervalMinutes;
                Singleton.Setting.Save();

                ProxyPoolService.Instance.GatewayService.BasePort = GatewayBasePort;
                ProxyPoolService.Instance.AutoFailoverEnabled = AutoFailover;

                StatusMessage = "Đã lưu cài đặt thành công!";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Lỗi khi lưu: {ex.Message}";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}
