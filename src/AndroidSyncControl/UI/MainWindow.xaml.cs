using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using AndroidSyncControl.DataClass;
using AndroidSyncControl.Infrastructure;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Services.Adb;
using AndroidSyncControl.Services.Device;
using AndroidSyncControl.Services.Proxy;
using AndroidSyncControl.Services.Profile;
using AndroidSyncControl.UI.Helpers;
using AndroidSyncControl.UI.ViewModels;

namespace AndroidSyncControl.UI
{
    /// <summary>
    /// Master Dashboard Window for Multi-Device Android Management, Proxy Pool &amp; Local Gateway.
    /// Clean, light-themed admin control center with vector icons, sidebar navigation,
    /// batch operations, proxy health check, and single-device screen mirroring window launcher.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly ObservableCollection<DeviceItemViewModel> _deviceList = new();
        private readonly List<DeviceItemViewModel> _allDevices = new();
        private readonly ProxyManagementViewModel _proxyVM = new();
        private readonly SettingsViewModel _settingsVM = new();

        private DeviceControlWindow? _controlWindow;
        private CancellationTokenSource? _hostInitCts;
        private volatile HostInfrastructureStatusSnapshot? _pendingHostStatus;
        private int _uiHostStatusQueued;
        private string? _lastRenderedHostSummary;
        private bool _isRefreshing = false;
        private bool _isBatchOperating = false;
        private bool _isSyncActive = false;
        public bool IsSyncActive => _isSyncActive;

        public MainWindow()
        {
            InitializeComponent();

            dgDevices.ItemsSource = _deviceList;
            dgProxies.ItemsSource = _proxyVM.FilteredProxies;
            cboMasterDevice.ItemsSource = _deviceList;

            this.Loaded += MainWindow_Loaded;
            this.Closed += MainWindow_Closed;

            // Double click device row to open control window or launch OTG assistant
            dgDevices.MouseDoubleClick += (s, e) =>
            {
                if (dgDevices.SelectedItem is DeviceItemViewModel item && !string.IsNullOrEmpty(item.Serial))
                {
                    if (item.Status.Contains("Chưa Ủy Quyền") || item.Status.Contains("Unauthorized"))
                    {
                        ShopeeBypassService.LaunchOtgAuthorizeAssistant(item.Serial);
                    }
                    else
                    {
                        OpenControlForDevice(item.Serial);
                    }
                }
            };

            // Subscribe to proxy collection updates to refresh badges & stats
            _proxyVM.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(ProxyManagementViewModel.SelectAllBadge) ||
                    e.PropertyName == nameof(ProxyManagementViewModel.DeleteBadge) ||
                    e.PropertyName == nameof(ProxyManagementViewModel.UnbindBadge) ||
                    e.PropertyName == nameof(ProxyManagementViewModel.CheckBadge))
                {
                    UpdateProxyToolbarBadges();
                }
                UpdateProxyEmptyState();
                UpdateMetricRibbon();
            };

            // Realtime log binding to footer
            ProxyPoolService.Instance.OnLog += msg =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    txtFooterSummary.Text = msg;
                });
            };
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            DeviceConnectionSupervisor.Instance.AttachedDevicesChanged += OnSupervisorAttachedDevicesChanged;
            DeviceConnectionSupervisor.Instance.Start();

            // Non-blocking L1 Host Infrastructure initialization off the UI thread
            var hostCtrl = ApplicationBootstrapper.HostController;
            if (hostCtrl is not null)
            {
                hostCtrl.StatusChanged += OnHostInfrastructureStatusChanged;
                _hostInitCts = new CancellationTokenSource();
                var ct = _hostInitCts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await hostCtrl.InitializeAsync(ct).ConfigureAwait(false);
                        if (!ct.IsCancellationRequested)
                            hostCtrl.StartMonitoring();
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        await Dispatcher.InvokeAsync(() => txtFooterSummary.Text = $"[L1 Host: Error] {ex.Message}");
                    }
                }, ct);
            }

            LoadSettingsToUi();
            UpdateProxyToolbarBadges();
            UpdateProxyEmptyState();

            await RefreshDeviceListAsync();
        }

        private void OnHostInfrastructureStatusChanged(HostInfrastructureStatusSnapshot snap)
        {
            // Coalesce burst notifications into a single WPF Dispatcher pass (no redundant UI rendering)
            _pendingHostStatus = snap;
            if (Interlocked.Exchange(ref _uiHostStatusQueued, 1) != 0)
                return;

            Dispatcher.InvokeAsync(() =>
            {
                Interlocked.Exchange(ref _uiHostStatusQueued, 0);
                var latest = _pendingHostStatus;
                if (latest is null || string.Equals(latest.SummaryText, _lastRenderedHostSummary, StringComparison.Ordinal))
                    return;

                _lastRenderedHostSummary = latest.SummaryText;
                txtFooterSummary.Text = latest.SummaryText;
            });
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            DeviceConnectionSupervisor.Instance.AttachedDevicesChanged -= OnSupervisorAttachedDevicesChanged;

            if (ApplicationBootstrapper.HostController is not null)
                ApplicationBootstrapper.HostController.StatusChanged -= OnHostInfrastructureStatusChanged;

            _hostInitCts?.Cancel();
            _hostInitCts?.Dispose();
            _hostInitCts = null;

            if (_controlWindow != null && _controlWindow.IsLoaded)
            {
                _controlWindow.Close();
                _controlWindow = null;
            }
        }

        private void OnSupervisorAttachedDevicesChanged(object? sender, EventArgs e)
        {
            Dispatcher.InvokeAsync(async () =>
            {
                await RefreshDeviceListAsync();

                // Smart auto-connect: only open if no control window and exactly 1 ready device
                // Prevents spam-opening when multiple devices plug/unplug
                var readyDevices = _deviceList.Where(d => d.Status.Contains("Sẵn sàng")).ToList();
                if (readyDevices.Count == 1
                    && (_controlWindow == null || !_controlWindow.IsLoaded))
                {
                    OpenControlForDevice(readyDevices[0].Serial);
                }
                // If unauthorized device found and no control window → auto-launch zero-click auth
                else if (_deviceList.Any(d => d.Status.Contains("Chưa Ủy Quyền")))
                {
                    var unauth = _deviceList.First(d => d.Status.Contains("Chưa Ủy Quyền"));
                    txtFooterSummary.Text = $"🔑 Phát hiện máy chưa ủy quyền {unauth.Serial} — đang chạy auto-auth...";
                    // Run zero-click auth in background process (auto_auth_engine.py)
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            string pyScript = System.IO.Path.Combine(
                                System.IO.Path.GetDirectoryName(AndroidToolchain.AdbPath) ?? string.Empty,
                                "..", "..", "auto_auth_engine.py");
                            if (System.IO.File.Exists(pyScript))
                            {
                                var psi = new System.Diagnostics.ProcessStartInfo
                                {
                                    FileName = "python",
                                    Arguments = $"\"{pyScript}\"",
                                    UseShellExecute = true,
                                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Minimized,
                                };
                                System.Diagnostics.Process.Start(psi);
                            }
                        }
                        catch { }
                    });
                }
            });
        }

        // ═════════════════════════════════════════════════════════════════════
        // NAVIGATION & VIEW SWITCHING (Menu Trái)
        // ═════════════════════════════════════════════════════════════════════

        private void NavTab_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;

            if (rbNavDevices.IsChecked == true)
            {
                panelDevicesView.Visibility = Visibility.Visible;
                panelProxyView.Visibility = Visibility.Collapsed;
                panelSyncView.Visibility = Visibility.Collapsed;
                panelSettingsView.Visibility = Visibility.Collapsed;

                txtPageTitle.Text = "Quản Lý Thiết Bị Android";
                txtPageSubtitle.Text = "Danh sách thiết bị kết nối, điều khiển đơn lẻ và thực thi tự động hóa hàng loạt";
                btnHeaderBypassAll.Visibility = Visibility.Visible;
            }
            else if (rbNavProxies.IsChecked == true)
            {
                panelDevicesView.Visibility = Visibility.Collapsed;
                panelProxyView.Visibility = Visibility.Visible;
                panelSyncView.Visibility = Visibility.Collapsed;
                panelSettingsView.Visibility = Visibility.Collapsed;

                txtPageTitle.Text = "Quản Lý Danh Sách Proxy & Gateway";
                txtPageSubtitle.Text = "Cấu hình HTTP/SOCKS5, xác thực credentials, Local Gateway (127.0.0.1:9000+) và tự động gán vào thiết bị";
                btnHeaderBypassAll.Visibility = Visibility.Collapsed;

                _proxyVM.RefreshStats();
                UpdateProxyEmptyState();
            }
            else if (rbNavSync.IsChecked == true)
            {
                panelDevicesView.Visibility = Visibility.Collapsed;
                panelProxyView.Visibility = Visibility.Collapsed;
                panelSyncView.Visibility = Visibility.Visible;
                panelSettingsView.Visibility = Visibility.Collapsed;

                txtPageTitle.Text = "Trung Tâm Điều Khiển Đồng Bộ (Multi-Device Sync)";
                txtPageSubtitle.Text = "Sao chép toàn bộ thao tác vuốt, chạm, gõ phím từ thiết bị chủ sang toàn bộ thiết bị con";
                btnHeaderBypassAll.Visibility = Visibility.Collapsed;

                if (cboMasterDevice.SelectedItem == null && _deviceList.Count > 0)
                {
                    cboMasterDevice.SelectedIndex = 0;
                }
            }
            else if (rbNavSettings.IsChecked == true)
            {
                panelDevicesView.Visibility = Visibility.Collapsed;
                panelProxyView.Visibility = Visibility.Collapsed;
                panelSyncView.Visibility = Visibility.Collapsed;
                panelSettingsView.Visibility = Visibility.Visible;

                txtPageTitle.Text = "Cấu Hình Hệ Thống & Cổng";
                txtPageSubtitle.Text = "Thiết lập đường dẫn ADB, Port Base và chu kỳ kiểm tra tự động";
                btnHeaderBypassAll.Visibility = Visibility.Collapsed;

                LoadSettingsToUi();
            }
        }

        // ═════════════════════════════════════════════════════════════════════
        // DEVICE MANAGEMENT & TELEMETRY
        // ═════════════════════════════════════════════════════════════════════

        public async Task RefreshDeviceListAsync()
        {
            if (_isRefreshing) return;
            _isRefreshing = true;

            try
            {
                txtFooterSummary.Text = "Đang quét thiết bị kết nối qua ADB...";
                var entries = await ShopeeBypassService.GetAllDeviceEntriesAsync();

                // Fan-out: query each device in parallel using DeviceSnapshot
                var tasks = entries.Select(async entry =>
                {
                    string s = entry.Serial;

                    // ── Unauthorized: broken screen / RSA not accepted ──────
                    if (entry.State.Equals("unauthorized", StringComparison.OrdinalIgnoreCase))
                    {
                        var unauthItem = new DeviceItemViewModel
                        {
                            IsSelected      = false,
                            Serial          = s,
                            Brand           = "UNKNOWN",
                            Model           = "Android Device",
                            AndroidVersion  = "Chưa cấp quyền",
                            AndroidId       = "---",
                            BatteryLevel    = "---",
                            AssignedProxy   = "---",
                            AssignedProfile = "Mặc định",
                            NetworkType     = "USB Cable",
                            IpAddress       = "---",
                            Status          = "⚠️ Chưa Ủy Quyền — Double-click để duyệt tự động",
                            StatusColor     = "#EF4444",
                            Progress        = 0,
                        };
                        unauthItem.PropertyChanged += OnDeviceItemPropertyChanged;
                        return unauthItem;
                    }

                    // ── Authorized: full parallel snapshot (SC-12.2 Real Data Only) ──
                    var snap = await DeviceTelemetryService.GetDeviceSnapshotAsync(s);
                    var assignedProxy = ProxyPoolService.Instance.Proxies.FirstOrDefault(p => p.AssignedDeviceSerial == s);

                    var item = new DeviceItemViewModel
                    {
                        IsSelected      = true,
                        Serial          = s,
                        Brand           = snap.Brand,
                        Model           = snap.Model,
                        AndroidVersion  = $"Android {snap.AndroidVersion} (API {snap.ApiLevel})",
                        AndroidId       = snap.AndroidId,
                        SocChip         = snap.SocChip,
                        BatteryLevel    = snap.BatteryLevel,
                        SerialHw        = snap.SerialHw,
                        AssignedProxy   = assignedProxy?.GatewayDisplay ?? "---",
                        AssignedProfile = "Mặc định",
                        NetworkType     = snap.NetworkType,
                        IpAddress       = snap.BestIp,
                        Status          = "Sẵn sàng",
                        StatusColor     = "#10B981",
                        Progress        = 0,
                    };

                    item.PropertyChanged += OnDeviceItemPropertyChanged;
                    return item;
                }).ToList();

                var deviceItems = await Task.WhenAll(tasks);

                _allDevices.Clear();
                _allDevices.AddRange(deviceItems);

                ApplySearchFilter();
                UpdateMetricRibbon();

                int readyCount  = deviceItems.Count(d => d.Status.Contains("Sẵn sàng"));
                int mobileCount = deviceItems.Count(d => d.NetworkType.Contains("4G"));
                txtFooterSummary.Text = deviceItems.Length > 0
                    ? $"Kết nối: {deviceItems.Length} thiết bị — {readyCount} sẵn sàng — {mobileCount} máy 4G"
                    : "Sẵn sàng • Chưa có thiết bị kết nối qua USB";
            }
            catch (Exception ex)
            {
                txtFooterSummary.Text = $"Lỗi quét thiết bị: {ex.Message}";
            }
            finally
            {
                _isRefreshing = false;
            }
        }

        private void OnDeviceItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DeviceItemViewModel.IsSelected))
            {
                UpdateSelectedBadge();
            }
        }

        private void UpdateSelectedBadge()
        {
            if (txtSelectedCountBadge == null || _deviceList == null) return;
            int selected = _deviceList.Count(d => d.IsSelected);
            int total = _deviceList.Count;
            txtSelectedCountBadge.Text = $"{selected}/{total} máy";
        }

        private void UpdateMetricRibbon()
        {
            int total = _deviceList.Count;
            int ready = _deviceList.Count(d => d.Status.Contains("Sẵn sàng"));
            int mobileIpCount = _deviceList.Count(d => d.NetworkType.Contains("4G"));

            txtStatTotalDevices.Text = total.ToString();
            txtStatReadyDevices.Text = ready.ToString();
            txtStatMobileIpDevices.Text = mobileIpCount.ToString();

            int runningPorts = ProxyPoolService.Instance.GatewayService.RunningGatewayCount;
            int deadProxies = ProxyPoolService.Instance.Proxies.Count(p => p.Status == ProxyStatus.Dead);

            txtStatGatewayPorts.Text = $"{runningPorts} Chạy";
            txtStatProxyDieWarning.Text = deadProxies > 0 ? $" • {deadProxies} Die!" : " • 0 Die";
            txtStatProxyDieWarning.Foreground = deadProxies > 0 ? System.Windows.Media.Brushes.Red : System.Windows.Media.Brushes.Gray;
        }

        private void ApplySearchFilter()
        {
            if (txtSearchFilter == null || panelEmptyState == null || dgDevices == null) return;
            string query = txtSearchFilter.Text?.Trim().ToLowerInvariant() ?? string.Empty;

            _deviceList.Clear();
            foreach (var item in _allDevices)
            {
                if (string.IsNullOrEmpty(query) ||
                    item.Model.ToLowerInvariant().Contains(query) ||
                    item.Serial.ToLowerInvariant().Contains(query) ||
                    item.IpAddress.ToLowerInvariant().Contains(query) ||
                    item.AssignedProxy.ToLowerInvariant().Contains(query))
                {
                    _deviceList.Add(item);
                }
            }

            if (_deviceList.Count == 0)
            {
                panelEmptyState.Visibility = Visibility.Visible;
                dgDevices.Visibility = Visibility.Collapsed;
            }
            else
            {
                panelEmptyState.Visibility = Visibility.Collapsed;
                dgDevices.Visibility = Visibility.Visible;
            }

            UpdateSelectedBadge();
        }

        public void OpenControlForDevice(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return;

            if (_controlWindow == null || !_controlWindow.IsLoaded)
            {
                _controlWindow = new DeviceControlWindow(serial);
                _controlWindow.Closed += (s, e) => _controlWindow = null;
                _controlWindow.Show();
            }
            else
            {
                _controlWindow.SwitchDevice(serial);
                if (_controlWindow.WindowState == WindowState.Minimized)
                {
                    _controlWindow.WindowState = WindowState.Normal;
                }
                _controlWindow.Activate();
            }
        }

        // ═════════════════════════════════════════════════════════════════════
        // DEVICE BATCH OPERATIONS
        // ═════════════════════════════════════════════════════════════════════

        private async Task RunSingleDeviceBypassAsync(DeviceItemViewModel dev)
        {
            dev.IsBusy = true;
            dev.Status = "Bắt đầu bypass...";
            dev.StatusColor = "#F59E0B";
            dev.Progress = 15;

            bool success = await ShopeeBypassService.BypassShopeeAsync(dev.Serial, step =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    dev.Status = step;
                    if (dev.Progress < 85) dev.Progress += 15;
                });
            });

            dev.IsBusy = false;
            dev.Progress = 100;
            if (success)
            {
                dev.Status = "Bypass thành công";
                dev.StatusColor = "#10B981";
            }
            else
            {
                dev.Status = "Bypass thất bại";
                dev.StatusColor = "#EF4444";
            }
        }

        private async Task RotateSingleDeviceIpAsync(DeviceItemViewModel dev)
        {
            dev.IsBusy = true;
            dev.Status = "Đang gạt Airplane mode...";
            dev.StatusColor = "#F59E0B";

            await ShopeeBypassService.RotateAirplaneModeAsync(dev.Serial);

            string newIp = await DeviceNetworkService.GetCurrentMobileIpAsync(dev.Serial);
            dev.IsBusy = false;
            if (!string.IsNullOrEmpty(newIp))
            {
                dev.IpAddress = newIp;
                dev.NetworkType = "4G Cellular";
                dev.Status = "Đổi IP thành công";
                dev.StatusColor = "#10B981";
            }
            else
            {
                dev.Status = "Đã gạt Airplane";
                dev.StatusColor = "#2563EB";
            }
        }

        private async void btnHeaderTakeover_Click(object sender, RoutedEventArgs e)
        {
            txtFooterSummary.Text = "Đang kiểm tra kết nối thiết bị...";
            var entries = await ShopeeBypassService.GetAllDeviceEntriesAsync();
            if (entries.Count == 0)
            {
                MessageBox.Show("Chưa phát hiện thiết bị cắm vào cổng USB.\nVui lòng cắm cáp kết nối điện thoại với máy tính!",
                    "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var first = entries[0];
            if (first.State.Equals("unauthorized", StringComparison.OrdinalIgnoreCase))
            {
                txtFooterSummary.Text = $"Thiết bị {first.Serial} chưa ủy quyền RSA. Đang mở trợ lý OTG duyệt màn hỏng...";
                ShopeeBypassService.LaunchOtgAuthorizeAssistant(first.Serial);
                return;
            }

            txtFooterSummary.Text = $"Đang chiếm quyền kiểm soát thiết bị {first.Serial}...";
            OpenControlForDevice(first.Serial);
        }

        private async void btnRefresh_Click(object sender, RoutedEventArgs e)
        {
            await RefreshDeviceListAsync();
        }

        private void txtSearchFilter_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            ApplySearchFilter();
        }

        private void chkSelectAll_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || _deviceList == null) return;
            foreach (var item in _deviceList) item.IsSelected = true;
            UpdateSelectedBadge();
        }

        private void chkSelectAll_Unchecked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || _deviceList == null) return;
            foreach (var item in _deviceList) item.IsSelected = false;
            UpdateSelectedBadge();
        }

        private async void btnBatchBypass_Click(object sender, RoutedEventArgs e)
        {
            if (_isBatchOperating) return;
            var selected = _deviceList.Where(d => d.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn ít nhất 1 thiết bị trong danh sách.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _isBatchOperating = true;
            txtFooterSummary.Text = $"Đang thực hiện Bypass Shopee trên {selected.Count} thiết bị đồng thời...";

            try
            {
                var tasks = selected.Select(dev => RunSingleDeviceBypassAsync(dev)).ToList();
                await Task.WhenAll(tasks);
                txtFooterSummary.Text = $"Hoàn tất Bypass cho {selected.Count} thiết bị.";
            }
            catch (Exception ex)
            {
                txtFooterSummary.Text = $"Lỗi khi Bypass: {ex.Message}";
            }
            finally
            {
                _isBatchOperating = false;
            }
        }

        private async void btnBatchRotateIp_Click(object sender, RoutedEventArgs e)
        {
            if (_isBatchOperating) return;
            var selected = _deviceList.Where(d => d.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn ít nhất 1 thiết bị.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _isBatchOperating = true;
            txtFooterSummary.Text = $"Đang xoay IP 4G trên {selected.Count} thiết bị...";

            try
            {
                var tasks = selected.Select(dev => RotateSingleDeviceIpAsync(dev)).ToList();
                await Task.WhenAll(tasks);
                txtFooterSummary.Text = $"Đã hoàn tất xoay IP trên {selected.Count} thiết bị.";
            }
            catch (Exception ex)
            {
                txtFooterSummary.Text = $"Lỗi xoay IP: {ex.Message}";
            }
            finally
            {
                _isBatchOperating = false;
            }
        }

        private async void btnBatchOpenShopee_Click(object sender, RoutedEventArgs e)
        {
            var selected = _deviceList.Where(d => d.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn ít nhất 1 thiết bị.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            txtFooterSummary.Text = $"Đang mở Shopee trên {selected.Count} thiết bị...";
            var tasks = selected.Select(async dev =>
            {
                await ShopeeBypassService.OpenShopeeAsync(dev.Serial);
                dev.Status = "Đã mở Shopee";
                dev.StatusColor = "#10B981";
            }).ToList();

            await Task.WhenAll(tasks);
            txtFooterSummary.Text = $"Đã mở Shopee trên {selected.Count} thiết bị.";
        }

        private async void btnBatchClearShopee_Click(object sender, RoutedEventArgs e)
        {
            var selected = _deviceList.Where(d => d.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn ít nhất 1 thiết bị.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            txtFooterSummary.Text = $"Đang dọn sạch cache Shopee trên {selected.Count} thiết bị...";
            var tasks = selected.Select(async dev =>
            {
                dev.Status = "Đang dọn cache...";
                dev.StatusColor = "#F59E0B";
                await AdbPackageService.ForceStopAsync(dev.Serial, "com.shopee.vn");
                await AdbPackageService.ClearDataAsync(dev.Serial, "com.shopee.vn");
                dev.Status = "Đã dọn sạch Shopee";
                dev.StatusColor = "#10B981";
            }).ToList();

            await Task.WhenAll(tasks);
            txtFooterSummary.Text = $"Đã dọn sạch cache Shopee trên {selected.Count} thiết bị.";
        }

        private async void btnBatchInstallApk_Click(object sender, RoutedEventArgs e)
        {
            var selected = _deviceList.Where(d => d.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn ít nhất 1 thiết bị.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dlg = new OpenFileDialog
            {
                Filter = "Android Package (*.apk)|*.apk|All Files (*.*)|*.*",
                Title = "Chọn tệp tin APK để cài đặt hàng loạt"
            };

            if (dlg.ShowDialog() == true)
            {
                string apkPath = dlg.FileName;
                txtFooterSummary.Text = $"Đang cài đặt APK trên {selected.Count} thiết bị...";

                var tasks = selected.Select(async dev =>
                {
                    dev.Status = "Đang cài đặt APK...";
                    dev.StatusColor = "#F59E0B";
                    var (ok, _) = await ShopeeBypassService.InstallApkDetailedAsync(dev.Serial, apkPath);
                    dev.Status = ok ? "Cài APK thành công" : "Cài APK thất bại";
                    dev.StatusColor = ok ? "#10B981" : "#EF4444";
                }).ToList();

                await Task.WhenAll(tasks);
                txtFooterSummary.Text = $"Hoàn tất cài đặt APK trên {selected.Count} thiết bị.";
            }
        }

        private async void btnBatchAssignProxy_Click(object sender, RoutedEventArgs e)
        {
            var selected = _deviceList.Where(d => d.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn ít nhất 1 thiết bị để gán proxy.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            txtFooterSummary.Text = $"Đang tự động gán proxy cho {selected.Count} thiết bị...";
            foreach (var dev in selected)
            {
                bool ok = await ProxyPoolService.Instance.AutoAssignBestProxyToDeviceAsync(dev.Serial);
                var assignedProxy = ProxyPoolService.Instance.Proxies.FirstOrDefault(p => p.AssignedDeviceSerial == dev.Serial);
                dev.AssignedProxy = assignedProxy != null ? assignedProxy.GatewayDisplay : "---";
            }
            UpdateMetricRibbon();
            txtFooterSummary.Text = $"Đã hoàn tất gán proxy cho {selected.Count} thiết bị.";
        }

        private async void btnBatchScreenshot_Click(object sender, RoutedEventArgs e)
        {
            var selected = _deviceList.Where(d => d.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn ít nhất 1 thiết bị để chụp màn hình.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "AndroidSyncControl", "Screenshots");
            Directory.CreateDirectory(outDir);

            txtFooterSummary.Text = $"Đang chụp màn hình {selected.Count} thiết bị...";
            var tasks = selected.Select(async dev =>
            {
                try
                {
                    string fileName = $"Screen_{dev.Serial}_{DateTime.Now:yyyyMMdd_HHmmss}.png";
                    string localPath = Path.Combine(outDir, fileName);
                    await AdbExecutor.RunAdbAsync(dev.Serial, $"shell screencap -p /sdcard/temp_screen.png");
                    await AdbExecutor.RunAdbAsync(dev.Serial, $"pull /sdcard/temp_screen.png \"{localPath}\"");
                    await AdbExecutor.RunAdbAsync(dev.Serial, $"shell rm /sdcard/temp_screen.png");
                }
                catch { }
            }).ToList();

            await Task.WhenAll(tasks);
            txtFooterSummary.Text = $"Đã lưu ảnh chụp màn hình vào thư mục {outDir}";
            try { System.Diagnostics.Process.Start("explorer.exe", outDir); } catch { }
        }

        private async void btnBatchReboot_Click(object sender, RoutedEventArgs e)
        {
            var selected = _deviceList.Where(d => d.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn ít nhất 1 thiết bị để khởi động lại.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var res = MessageBox.Show($"Bạn có chắc chắn muốn khởi động lại {selected.Count} thiết bị đã chọn?", "Xác Nhận", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;

            txtFooterSummary.Text = $"Đang khởi động lại {selected.Count} thiết bị...";
            var tasks = selected.Select(async dev =>
            {
                dev.Status = "Đang khởi động lại...";
                dev.StatusColor = "#EF4444";
                await ShopeeBypassService.RebootAsync(dev.Serial);
            }).ToList();

            await Task.WhenAll(tasks);
            txtFooterSummary.Text = $"Đã gửi lệnh khởi động lại tới {selected.Count} thiết bị.";
        }

        // ═════════════════════════════════════════════════════════════════════
        // DATAGRID DEVICE ROW ACTIONS & CONTEXT MENU
        // ═════════════════════════════════════════════════════════════════════

        private void btnRowOpenControl_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.Tag is string serial && !string.IsNullOrEmpty(serial))
            {
                OpenControlForDevice(serial);
            }
        }

        private async void btnRowQuickBypass_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.Tag is string serial && !string.IsNullOrEmpty(serial))
            {
                var dev = _deviceList.FirstOrDefault(d => d.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase));
                if (dev != null) await RunSingleDeviceBypassAsync(dev);
            }
        }

        private void btnRowQuickAssignProxy_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.Tag is string serial && !string.IsNullOrEmpty(serial))
            {
                ShowSelectProxyDialog(serial);
            }
        }

        private void mnuRowOpenControl_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item && !string.IsNullOrEmpty(item.Serial))
            {
                OpenControlForDevice(item.Serial);
            }
        }

        private async void mnuRowQuickBypass_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
                await RunSingleDeviceBypassAsync(item);
        }

        private async void mnuRowRotateIp_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
                await RotateSingleDeviceIpAsync(item);
        }

        private async void mnuRowOpenShopee_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
            {
                await ShopeeBypassService.OpenShopeeAsync(item.Serial);
                item.Status = "Đã mở Shopee";
                item.StatusColor = "#10B981";
            }
        }

        private async void mnuRowClearCache_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
            {
                item.Status = "Đang dọn cache...";
                item.StatusColor = "#F59E0B";
                await AdbPackageService.ForceStopAsync(item.Serial, "com.shopee.vn");
                await AdbPackageService.ClearDataAsync(item.Serial, "com.shopee.vn");
                item.Status = "Đã dọn sạch Shopee";
                item.StatusColor = "#10B981";
            }
        }

        private async void mnuRowAssignBestProxy_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
            {
                bool ok = await ProxyPoolService.Instance.AutoAssignBestProxyToDeviceAsync(item.Serial);
                if (ok)
                {
                    var p = ProxyPoolService.Instance.Proxies.FirstOrDefault(x => x.AssignedDeviceSerial == item.Serial);
                    item.AssignedProxy = p != null ? p.GatewayDisplay : "---";
                    UpdateMetricRibbon();
                    MessageBox.Show($"Đã gán proxy {p?.FullAddress} qua Gateway {p?.GatewayDisplay} cho máy {item.Model}.", "Thành Công", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show("Không tìm thấy proxy nào còn sống (Live) để gán!", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        private void mnuRowSelectProxy_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
            {
                ShowSelectProxyDialog(item.Serial);
            }
        }

        private void mnuRowUnassignProxy_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
            {
                ProxyPoolService.Instance.UnassignProxyFromDevice(item.Serial);
                item.AssignedProxy = "---";
                UpdateMetricRibbon();
                txtFooterSummary.Text = $"Đã hủy liên kết proxy khỏi thiết bị {item.Serial}.";
            }
        }

        private async void mnuRowScreenshot_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
            {
                string outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "AndroidSyncControl", "Screenshots");
                Directory.CreateDirectory(outDir);
                string fileName = $"Screen_{item.Serial}_{DateTime.Now:yyyyMMdd_HHmmss}.png";
                string localPath = Path.Combine(outDir, fileName);

                try
                {
                    await AdbExecutor.RunAdbAsync(item.Serial, $"shell screencap -p /sdcard/temp_screen.png");
                    await AdbExecutor.RunAdbAsync(item.Serial, $"pull /sdcard/temp_screen.png \"{localPath}\"");
                    await AdbExecutor.RunAdbAsync(item.Serial, $"shell rm /sdcard/temp_screen.png");
                    System.Diagnostics.Process.Start("explorer.exe", localPath);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Lỗi chụp màn hình: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private async void mnuRowInstallApk_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
            {
                var dlg = new OpenFileDialog
                {
                    Filter = "Android Package (*.apk)|*.apk|All Files (*.*)|*.*",
                    Title = $"Cài đặt APK cho {item.Model}"
                };

                if (dlg.ShowDialog() == true)
                {
                    item.Status = "Đang cài APK...";
                    item.StatusColor = "#F59E0B";
                    var (ok, _) = await ShopeeBypassService.InstallApkDetailedAsync(item.Serial, dlg.FileName);
                    item.Status = ok ? "Cài APK thành công" : "Cài APK thất bại";
                    item.StatusColor = ok ? "#10B981" : "#EF4444";
                }
            }
        }

        private async void mnuRowReboot_Click(object sender, RoutedEventArgs e)
        {
            if (dgDevices.SelectedItem is DeviceItemViewModel item)
            {
                var result = MessageBox.Show($"Bạn có chắc chắn muốn khởi động lại {item.Model} ({item.Serial})?", 
                    "Xác Nhận", MessageBoxButton.YesNo, MessageBoxImage.Question);
                
                if (result == MessageBoxResult.Yes)
                {
                    item.Status = "Đang khởi động lại...";
                    item.StatusColor = "#EF4444";
                    await ShopeeBypassService.RebootAsync(item.Serial);
                }
            }
        }

        private void ShowSelectProxyDialog(string serial)
        {
            var dlg = new SelectProxyDialog(serial) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                _ = Task.Run(async () =>
                {
                    if (dlg.AutoPickBest)
                    {
                        await ProxyPoolService.Instance.AutoAssignBestProxyToDeviceAsync(serial);
                    }
                    else if (dlg.SelectedProxy != null)
                    {
                        await ProxyPoolService.Instance.AssignProxyToDeviceAsync(serial, dlg.SelectedProxy);
                    }

                    await Dispatcher.InvokeAsync(() =>
                    {
                        var dev = _deviceList.FirstOrDefault(d => d.Serial == serial);
                        var assigned = ProxyPoolService.Instance.Proxies.FirstOrDefault(p => p.AssignedDeviceSerial == serial);
                        if (dev != null)
                        {
                            dev.AssignedProxy = assigned != null ? assigned.GatewayDisplay : "---";
                        }
                        UpdateMetricRibbon();
                    });
                });
            }
        }

        // ═════════════════════════════════════════════════════════════════════
        // PROXY MANAGEMENT (CORE SECTION - EXACT USER SPEC)
        // ═════════════════════════════════════════════════════════════════════

        private void UpdateProxyToolbarBadges()
        {
            if (chkSelectAllProxies == null || txtBtnDeleteLabel == null) return;
            chkSelectAllProxies.Content = _proxyVM.SelectAllBadge;
            txtBtnDeleteLabel.Text = _proxyVM.DeleteBadge;
            txtBtnUnbindLabel.Text = _proxyVM.UnbindBadge;
            txtBtnCheckLabel.Text = _proxyVM.CheckBadge;
        }

        private void UpdateProxyEmptyState()
        {
            if (panelProxyEmptyState == null || dgProxies == null) return;
            if (_proxyVM.Proxies.Count == 0)
            {
                panelProxyEmptyState.Visibility = Visibility.Visible;
                dgProxies.Visibility = Visibility.Collapsed;
            }
            else
            {
                panelProxyEmptyState.Visibility = Visibility.Collapsed;
                dgProxies.Visibility = Visibility.Visible;
            }
        }

        private void btnProxyRefresh_Click(object sender, RoutedEventArgs e)
        {
            _proxyVM.RefreshStats();
            UpdateProxyToolbarBadges();
            UpdateProxyEmptyState();
            UpdateMetricRibbon();
            txtFooterSummary.Text = $"Đã làm mới danh sách proxy ({_proxyVM.TotalCount} proxy, {_proxyVM.LiveCount} Live).";
        }

        private void btnProxyAdd_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new ImportProxyDialog { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ImportedItems.Count > 0)
            {
                ProxyPoolService.Instance.AddRange(dlg.ImportedItems);
                _proxyVM.RefreshStats();
                UpdateProxyToolbarBadges();
                UpdateProxyEmptyState();
                UpdateMetricRibbon();
                txtFooterSummary.Text = $"Đã thêm thành công {dlg.ImportedItems.Count} proxy vào hệ thống.";

                // Auto test newly added proxies
                _ = _proxyVM.CheckSelectedAsync();
            }
        }

        private void chkSelectAllProxies_Checked(object sender, RoutedEventArgs e)
        {
            _proxyVM.SelectAll(true);
            UpdateProxyToolbarBadges();
        }

        private void chkSelectAllProxies_Unchecked(object sender, RoutedEventArgs e)
        {
            _proxyVM.SelectAll(false);
            UpdateProxyToolbarBadges();
        }

        private void btnProxyDeleteSelected_Click(object sender, RoutedEventArgs e)
        {
            int count = _proxyVM.SelectedCount;
            if (count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn ít nhất 1 proxy để xóa.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var res = MessageBox.Show($"Bạn có chắc chắn muốn xóa {count} proxy đã chọn?", "Xác Nhận Xóa", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res == MessageBoxResult.Yes)
            {
                _proxyVM.DeleteSelected();
                UpdateProxyToolbarBadges();
                UpdateProxyEmptyState();
                UpdateMetricRibbon();
                txtFooterSummary.Text = $"Đã xóa {count} proxy.";
            }
        }

        private void btnProxyUnbindSelected_Click(object sender, RoutedEventArgs e)
        {
            int count = _proxyVM.SelectedCount;
            if (count == 0)
            {
                MessageBox.Show("Vui lòng tick chọn proxy cần hủy liên kết.", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _proxyVM.UnbindSelected();
            // Update device list display
            foreach (var d in _deviceList)
            {
                var assigned = ProxyPoolService.Instance.Proxies.FirstOrDefault(p => p.AssignedDeviceSerial == d.Serial);
                d.AssignedProxy = assigned != null ? assigned.GatewayDisplay : "---";
            }
            UpdateMetricRibbon();
            txtFooterSummary.Text = $"Đã hủy liên kết các proxy đã chọn khỏi thiết bị.";
        }

        private async void btnProxyCheckSelected_Click(object sender, RoutedEventArgs e)
        {
            await _proxyVM.CheckSelectedAsync();
            UpdateMetricRibbon();
        }

        private async void btnProxyAutoAssign_Click(object sender, RoutedEventArgs e)
        {
            var unassignedDevices = _deviceList.Where(d => d.AssignedProxy == "---" || string.IsNullOrEmpty(d.AssignedProxy)).ToList();
            if (unassignedDevices.Count == 0)
            {
                MessageBox.Show("Tất cả thiết bị đều đã được gán proxy!", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int assignedCount = 0;
            foreach (var dev in unassignedDevices)
            {
                bool ok = await ProxyPoolService.Instance.AutoAssignBestProxyToDeviceAsync(dev.Serial);
                if (ok)
                {
                    assignedCount++;
                    var p = ProxyPoolService.Instance.Proxies.FirstOrDefault(x => x.AssignedDeviceSerial == dev.Serial);
                    dev.AssignedProxy = p != null ? p.GatewayDisplay : "---";
                }
            }

            _proxyVM.RefreshStats();
            UpdateMetricRibbon();
            txtFooterSummary.Text = $"Đã tự động gán proxy cho {assignedCount}/{unassignedDevices.Count} thiết bị.";
        }

        private void btnProxyRestartGateway_Click(object sender, RoutedEventArgs e)
        {
            ProxyPoolService.Instance.GatewayService.RestartAllGateways();
            UpdateMetricRibbon();
            MessageBox.Show("Đã khởi động lại toàn bộ cổng Local Gateway.", "Thành Công", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void txtProxySearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            _proxyVM.SearchFilter = txtProxySearch.Text;
            UpdateProxyEmptyState();
        }

        private async void btnProxyRowCheck_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.Tag is ProxyItem item)
            {
                txtFooterSummary.Text = $"Đang kiểm tra proxy {item.FullAddress}...";
                bool ok = await ProxyPoolService.Instance.TestProxyAsync(item);
                UpdateMetricRibbon();
                txtFooterSummary.Text = ok 
                    ? $"Proxy {item.FullAddress} Live! IP: {item.OutgoingIp} ({item.LatencyMs}ms)" 
                    : $"Proxy {item.FullAddress} Die!";
            }
        }

        private void btnProxyRowAssign_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.Tag is ProxyItem proxy)
            {
                if (_deviceList.Count == 0)
                {
                    MessageBox.Show("Chưa có thiết bị nào kết nối để gán proxy!", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // Pick an available device
                var targetDev = _deviceList.FirstOrDefault(d => d.AssignedProxy == "---") ?? _deviceList[0];
                _ = Task.Run(async () =>
                {
                    await ProxyPoolService.Instance.AssignProxyToDeviceAsync(targetDev.Serial, proxy);
                    Dispatcher.Invoke(() =>
                    {
                        targetDev.AssignedProxy = proxy.GatewayDisplay;
                        _proxyVM.RefreshStats();
                        UpdateMetricRibbon();
                        txtFooterSummary.Text = $"Đã gán proxy {proxy.FullAddress} cho máy {targetDev.Model}.";
                    });
                });
            }
        }

        private void btnProxyRowUnassign_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.Tag is ProxyItem proxy && !string.IsNullOrEmpty(proxy.AssignedDeviceSerial))
            {
                string serial = proxy.AssignedDeviceSerial;
                ProxyPoolService.Instance.UnassignProxyFromDevice(serial);
                var dev = _deviceList.FirstOrDefault(d => d.Serial == serial);
                if (dev != null) dev.AssignedProxy = "---";
                _proxyVM.RefreshStats();
                UpdateMetricRibbon();
                txtFooterSummary.Text = $"Đã hủy gán proxy khỏi thiết bị {serial}.";
            }
        }

        private void btnProxyRowDelete_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.Tag is ProxyItem proxy)
            {
                ProxyPoolService.Instance.RemoveProxy(proxy);
                _proxyVM.RefreshStats();
                UpdateProxyToolbarBadges();
                UpdateProxyEmptyState();
                UpdateMetricRibbon();
            }
        }

        // ═════════════════════════════════════════════════════════════════════
        // MULTI-DEVICE SYNC CONTROL
        // ═════════════════════════════════════════════════════════════════════

        private void btnStartSync_Click(object sender, RoutedEventArgs e)
        {
            if (cboMasterDevice.SelectedItem is not DeviceItemViewModel master)
            {
                MessageBox.Show("Vui lòng chọn 1 thiết bị chủ (Master).", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _isSyncActive = true;
            btnStartSync.IsEnabled = false;
            btnStopSync.IsEnabled = true;
            txtSyncStatus.Text = $"Đang đồng bộ từ máy chủ: {master.Model} ({master.Serial}) sang các máy con...";
            txtSyncStatus.Foreground = System.Windows.Media.Brushes.Green;
        }

        private void btnStopSync_Click(object sender, RoutedEventArgs e)
        {
            _isSyncActive = false;
            btnStartSync.IsEnabled = true;
            btnStopSync.IsEnabled = false;
            txtSyncStatus.Text = "Đã dừng đồng bộ thao tác.";
            txtSyncStatus.Foreground = System.Windows.Media.Brushes.Gray;
        }

        private async Task SendKeyEventToAllAsync(int keyCode)
        {
            var targets = _deviceList.Where(d => d.IsSelected).ToList();
            if (targets.Count == 0) targets = _deviceList.ToList();

            var tasks = targets.Select(d => AdbExecutor.RunAdbAsync(d.Serial, $"shell input keyevent {keyCode}")).ToList();
            await Task.WhenAll(tasks);
        }

        private async void btnSyncHome_Click(object sender, RoutedEventArgs e) => await SendKeyEventToAllAsync(3);
        private async void btnSyncBack_Click(object sender, RoutedEventArgs e) => await SendKeyEventToAllAsync(4);
        private async void btnSyncRecent_Click(object sender, RoutedEventArgs e) => await SendKeyEventToAllAsync(187);
        private async void btnSyncPower_Click(object sender, RoutedEventArgs e) => await SendKeyEventToAllAsync(26);

        // ═════════════════════════════════════════════════════════════════════
        // SETTINGS VIEW
        // ═════════════════════════════════════════════════════════════════════

        private void LoadSettingsToUi()
        {
            txtSettingAdbPath.Text = _settingsVM.AdbPath;
            txtSettingGatewayPort.Text = _settingsVM.GatewayBasePort.ToString();
            txtSettingDevicePoll.Text = _settingsVM.DevicePollIntervalSeconds.ToString();
            txtSettingProxyCheckInterval.Text = _settingsVM.ProxyCheckIntervalMinutes.ToString();
            chkSettingAutoFailover.IsChecked = _settingsVM.AutoFailover;
        }

        private void btnSaveSettings_Click(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(txtSettingGatewayPort.Text, out int gwPort))
                _settingsVM.GatewayBasePort = gwPort;
            if (int.TryParse(txtSettingDevicePoll.Text, out int devPoll))
                _settingsVM.DevicePollIntervalSeconds = devPoll;
            if (int.TryParse(txtSettingProxyCheckInterval.Text, out int pCheck))
                _settingsVM.ProxyCheckIntervalMinutes = pCheck;

            _settingsVM.AutoFailover = chkSettingAutoFailover.IsChecked == true;
            _settingsVM.Save();

            MessageBox.Show("Đã lưu cấu hình thành công!", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void btnResetSettings_Click(object sender, RoutedEventArgs e)
        {
            _settingsVM.GatewayBasePort = 9000;
            _settingsVM.DevicePollIntervalSeconds = 3;
            _settingsVM.ProxyCheckIntervalMinutes = 5;
            _settingsVM.AutoFailover = true;
            LoadSettingsToUi();
            _settingsVM.Save();
        }
    }
}
