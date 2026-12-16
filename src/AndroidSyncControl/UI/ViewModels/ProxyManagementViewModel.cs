using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Data;
using AndroidSyncControl.Services.Proxy;

namespace AndroidSyncControl.UI.ViewModels
{
    public class ProxyManagementViewModel : INotifyPropertyChanged
    {
        private string _searchFilter = string.Empty;
        private bool? _isAllSelected = false;
        private int _selectedCount = 0;
        private bool _isBusy = false;
        private string _statusMessage = "Sẵn sàng";

        public ObservableCollection<ProxyItem> Proxies => ProxyPoolService.Instance.Proxies;
        public ICollectionView FilteredProxies { get; }

        public string SearchFilter
        {
            get => _searchFilter;
            set
            {
                if (_searchFilter != value)
                {
                    _searchFilter = value;
                    OnPropertyChanged();
                    FilteredProxies.Refresh();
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
                    OnPropertyChanged(nameof(SelectAllBadge));
                    OnPropertyChanged(nameof(DeleteBadge));
                    OnPropertyChanged(nameof(UnbindBadge));
                    OnPropertyChanged(nameof(CheckBadge));
                }
            }
        }

        public string SelectAllBadge => $"Chọn tất cả ({SelectedCount}/{Proxies.Count})";
        public string DeleteBadge => $"Xóa ({SelectedCount})";
        public string UnbindBadge => $"Hủy liên kết ({SelectedCount})";
        public string CheckBadge => $"Kiểm tra ({SelectedCount})";

        public int TotalCount => Proxies.Count;
        public int LiveCount => Proxies.Count(p => p.Status == ProxyStatus.Live);
        public int DeadCount => Proxies.Count(p => p.Status == ProxyStatus.Dead);
        public int AssignedCount => Proxies.Count(p => !string.IsNullOrEmpty(p.AssignedDeviceSerial));
        public int RunningGatewaysCount => ProxyPoolService.Instance.GatewayService.RunningGatewayCount;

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

        public ProxyManagementViewModel()
        {
            FilteredProxies = CollectionViewSource.GetDefaultView(Proxies);
            FilteredProxies.Filter = FilterProxyItem;

            Proxies.CollectionChanged += (s, e) =>
            {
                if (e.NewItems != null)
                {
                    foreach (ProxyItem item in e.NewItems)
                        item.PropertyChanged += OnProxyItemPropertyChanged;
                }
                if (e.OldItems != null)
                {
                    foreach (ProxyItem item in e.OldItems)
                        item.PropertyChanged -= OnProxyItemPropertyChanged;
                }
                RefreshStats();
            };

            foreach (var item in Proxies)
            {
                item.PropertyChanged += OnProxyItemPropertyChanged;
            }

            RefreshStats();
        }

        private bool FilterProxyItem(object obj)
        {
            if (obj is not ProxyItem item) return false;
            if (string.IsNullOrWhiteSpace(_searchFilter)) return true;

            string query = _searchFilter.Trim().ToLowerInvariant();
            return item.Host.ToLowerInvariant().Contains(query) ||
                   item.Port.ToString().Contains(query) ||
                   (item.Username != null && item.Username.ToLowerInvariant().Contains(query)) ||
                   (item.OutgoingIp != null && item.OutgoingIp.ToLowerInvariant().Contains(query)) ||
                   (item.AssignedDeviceSerial != null && item.AssignedDeviceSerial.ToLowerInvariant().Contains(query));
        }

        private void OnProxyItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ProxyItem.IsSelected))
            {
                UpdateSelectionCount();
            }
            else if (e.PropertyName == nameof(ProxyItem.Status) || 
                     e.PropertyName == nameof(ProxyItem.AssignedDeviceSerial) ||
                     e.PropertyName == nameof(ProxyItem.LocalGatewayPort))
            {
                RefreshStats();
            }
        }

        public void RefreshStats()
        {
            UpdateSelectionCount();
            OnPropertyChanged(nameof(TotalCount));
            OnPropertyChanged(nameof(LiveCount));
            OnPropertyChanged(nameof(DeadCount));
            OnPropertyChanged(nameof(AssignedCount));
            OnPropertyChanged(nameof(RunningGatewaysCount));
            OnPropertyChanged(nameof(SelectAllBadge));
        }

        public void UpdateSelectionCount()
        {
            SelectedCount = Proxies.Count(p => p.IsSelected);
            if (Proxies.Count == 0)
                IsAllSelected = false;
            else if (SelectedCount == Proxies.Count)
                IsAllSelected = true;
            else if (SelectedCount == 0)
                IsAllSelected = false;
            else
                IsAllSelected = null;
        }

        public void SelectAll(bool select)
        {
            foreach (var p in Proxies)
            {
                p.IsSelected = select;
            }
            UpdateSelectionCount();
        }

        public void DeleteSelected()
        {
            ProxyPoolService.Instance.RemoveSelected();
            RefreshStats();
        }

        public void UnbindSelected()
        {
            var selectedWithDevices = Proxies.Where(p => p.IsSelected && !string.IsNullOrEmpty(p.AssignedDeviceSerial)).ToList();
            foreach (var p in selectedWithDevices)
            {
                if (!string.IsNullOrEmpty(p.AssignedDeviceSerial))
                {
                    ProxyPoolService.Instance.UnassignProxyFromDevice(p.AssignedDeviceSerial);
                }
            }
            RefreshStats();
        }

        public async Task CheckSelectedAsync()
        {
            var targetList = Proxies.Where(p => p.IsSelected).ToList();
            if (targetList.Count == 0)
            {
                targetList = Proxies.ToList();
            }

            if (targetList.Count == 0) return;

            IsBusy = true;
            StatusMessage = $"Đang kiểm tra {targetList.Count} proxy...";

            try
            {
                using var semaphore = new System.Threading.SemaphoreSlim(8);
                var tasks = targetList.Select(async p =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        await ProxyPoolService.Instance.TestProxyAsync(p);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }).ToList();

                await Task.WhenAll(tasks);
                ProxyPoolService.Instance.SaveProxies();
                StatusMessage = $"Đã kiểm tra xong {targetList.Count} proxy.";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Lỗi kiểm tra proxy: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
                RefreshStats();
            }
        }

        public async Task AutoAssignToDeviceAsync(string serial)
        {
            await ProxyPoolService.Instance.AutoAssignBestProxyToDeviceAsync(serial);
            RefreshStats();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}
