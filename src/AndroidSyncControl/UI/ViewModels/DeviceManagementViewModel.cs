using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Data;
using AndroidSyncControl.Services.Adb;
using AndroidSyncControl.Services.Device;
using AndroidSyncControl.Services.Proxy;
using AndroidSyncControl.Services.Profile;
using AndroidSyncControl.UI.Helpers;

namespace AndroidSyncControl.UI.ViewModels
{
    public class DeviceManagementViewModel : INotifyPropertyChanged
    {
        private readonly ObservableCollection<DeviceItemViewModel> _devices = new();
        private readonly List<DeviceItemViewModel> _allDevices = new();
        private string _searchFilter = string.Empty;
        private bool? _isAllSelected = true;
        private int _selectedCount = 0;
        private bool _isBusy = false;
        private string _statusMessage = "Sẵn sàng";

        public ObservableCollection<DeviceItemViewModel> Devices => _devices;
        public ICollectionView FilteredDevices { get; }

        public string SearchFilter
        {
            get => _searchFilter;
            set
            {
                if (_searchFilter != value)
                {
                    _searchFilter = value;
                    OnPropertyChanged();
                    FilteredDevices.Refresh();
                }
            }
        }

        public bool? IsAllSelected
        {
            get => _isAllSelected;
            set
            {
                if (_isAllSelected != value)
                {
                    _isAllSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public int SelectedCount
        {
            get => _selectedCount;
            private set
            {
                if (_selectedCount != value)
                {
                    _selectedCount = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SelectedBadge));
                }
            }
        }

        public string SelectedBadge => $"{SelectedCount}/{_devices.Count} máy";

        public int TotalDevices => _devices.Count;
        public int ReadyDevices => _devices.Count(d => d.Status.Contains("Sẵn sàng"));
        public int MobileIpDevices => _devices.Count(d => d.NetworkType.Contains("4G"));
        public int AssignedProxyDevices => _devices.Count(d => d.AssignedProxy != "---" && !string.IsNullOrEmpty(d.AssignedProxy));

        public bool IsBusy
        {
            get => _isBusy;
            set { _isBusy = value; OnPropertyChanged(); }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            set { _statusMessage = value; OnPropertyChanged(); }
        }

        public DeviceManagementViewModel()
        {
            FilteredDevices = CollectionViewSource.GetDefaultView(_devices);
            FilteredDevices.Filter = FilterDeviceItem;
        }

        private bool FilterDeviceItem(object obj)
        {
            if (obj is not DeviceItemViewModel item) return false;
            if (string.IsNullOrWhiteSpace(_searchFilter)) return true;

            string query = _searchFilter.Trim().ToLowerInvariant();
            return (item.Model != null && item.Model.ToLowerInvariant().Contains(query)) ||
                   (item.Serial != null && item.Serial.ToLowerInvariant().Contains(query)) ||
                   (item.IpAddress != null && item.IpAddress.ToLowerInvariant().Contains(query)) ||
                   (item.NetworkType != null && item.NetworkType.ToLowerInvariant().Contains(query)) ||
                   (item.AndroidVersion != null && item.AndroidVersion.ToLowerInvariant().Contains(query)) ||
                   (item.AssignedProxy != null && item.AssignedProxy.ToLowerInvariant().Contains(query));
        }

        public async Task RefreshDevicesAsync()
        {
            if (_isBusy) return;
            _isBusy = true;
            StatusMessage = "Đang quét thiết bị kết nối qua ADB...";

            try
            {
                var serials = await DeviceTelemetryService.GetAllConnectedDevicesAsync();

                var tasks = serials.Select(async s =>
                {
                    string model = await DeviceTelemetryService.GetDeviceModelAsync(s);
                    string androidVer = await DeviceTelemetryService.GetAndroidVersionAsync(s);
                    string mobileIp = await DeviceNetworkService.GetCurrentMobileIpAsync(s);
                    bool hasMobile = !string.IsNullOrEmpty(mobileIp);
                    string netType = hasMobile ? "4G Cellular" : "WiFi / LAN";
                    string ipAddr = hasMobile ? mobileIp : "Local IP";

                    // Check assigned proxy
                    var assignedProxyItem = ProxyPoolService.Instance.Proxies.FirstOrDefault(p => p.AssignedDeviceSerial == s);
                    string proxyDisplay = assignedProxyItem != null ? assignedProxyItem.GatewayDisplay : "---";

                    var item = new DeviceItemViewModel
                    {
                        IsSelected = true,
                        Serial = s,
                        Model = model,
                        AndroidVersion = androidVer,
                        AssignedProxy = proxyDisplay,
                        AssignedProfile = "Mặc định",
                        NetworkType = netType,
                        IpAddress = ipAddr,
                        Status = "Sẵn sàng",
                        StatusColor = "#10B981",
                        Progress = 0
                    };

                    item.PropertyChanged += OnDeviceItemPropertyChanged;
                    return item;
                }).ToList();

                var deviceItems = await Task.WhenAll(tasks);

                _devices.Clear();
                foreach (var d in deviceItems)
                {
                    _devices.Add(d);
                }

                UpdateSelectionCount();
                RefreshStats();
                StatusMessage = deviceItems.Length > 0
                    ? $"Đang kết nối {deviceItems.Length} thiết bị ({MobileIpDevices} máy 4G)"
                    : "Sẵn sàng • Chưa có thiết bị kết nối";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Lỗi quét thiết bị: {ex.Message}";
            }
            finally
            {
                _isBusy = false;
            }
        }

        private void OnDeviceItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DeviceItemViewModel.IsSelected))
            {
                UpdateSelectionCount();
            }
            else if (e.PropertyName == nameof(DeviceItemViewModel.Status))
            {
                RefreshStats();
            }
        }

        public void UpdateSelectionCount()
        {
            SelectedCount = _devices.Count(d => d.IsSelected);
            if (_devices.Count == 0)
                IsAllSelected = false;
            else if (SelectedCount == _devices.Count)
                IsAllSelected = true;
            else if (SelectedCount == 0)
                IsAllSelected = false;
            else
                IsAllSelected = null;
        }

        public void SelectAll(bool select)
        {
            foreach (var d in _devices)
            {
                d.IsSelected = select;
            }
            UpdateSelectionCount();
        }

        public void RefreshStats()
        {
            OnPropertyChanged(nameof(TotalDevices));
            OnPropertyChanged(nameof(ReadyDevices));
            OnPropertyChanged(nameof(MobileIpDevices));
            OnPropertyChanged(nameof(AssignedProxyDevices));
            OnPropertyChanged(nameof(SelectedBadge));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}
