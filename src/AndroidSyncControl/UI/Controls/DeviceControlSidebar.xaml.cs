using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AndroidSyncControl.Infrastructure;
using AndroidSyncControl.Services.Adb;
using AndroidSyncControl.Services.Device;
using Microsoft.Win32;

namespace AndroidSyncControl.UI.Controls
{
    public partial class DeviceControlSidebar : UserControl
    {
        public Func<string>? GetCurrentDeviceId { get; set; }
        public Action? RequestAutoFit { get; set; }
        public Action? RequestFocusScrcpy { get; set; }
        public Action? RequestPasteScrcpy { get; set; }
        public Action<string?>? RequestPasteToDevice { get; set; }

        public DeviceControlSidebar()
        {
            InitializeComponent();
            ApplyVersionInfo();
            txt_input.TextChanged += (s, e) =>
            {
                bool hasText = !string.IsNullOrWhiteSpace(txt_input.Text);
                btn_send_text.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            };
        }

        public static string GetDisplayVersion()
        {
            try
            {
                var meta = InstallationMetadata.Load();
                if (!string.IsNullOrWhiteSpace(meta?.Version))
                    return $"v{meta.Version}";
            }
            catch { }

            try
            {
                string vFile = Path.Combine(AppPaths.AppDir, "VERSION");
                if (File.Exists(vFile))
                {
                    string v = File.ReadAllText(vFile).Trim();
                    if (!string.IsNullOrEmpty(v)) return $"v{v}";
                }
            }
            catch { }

            var curVer = Update.UpdateService.CurrentVersion;
            return $"v{curVer.Major}.{curVer.Minor}.{Math.Max(0, curVer.Build)}";
        }

        private void ApplyVersionInfo()
        {
            string ver = GetDisplayVersion();
            if (txt_version != null) txt_version.Text = ver;
            if (txt_update_ver_tag != null) txt_update_ver_tag.Text = ver;
        }

        public void SetInputText(string text)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!txt_input.IsKeyboardFocusWithin)
                    txt_input.Text = text ?? string.Empty;
            });
        }

        private string ActiveDeviceId => GetCurrentDeviceId?.Invoke() ?? string.Empty;

        public void UpdateConnectionStatus(string? deviceName, string status, string dotColorHex, bool isConnected = false)
        {
            Dispatcher.InvokeAsync(() =>
            {
                bool actuallyConnected = isConnected ||
                    (!string.IsNullOrWhiteSpace(deviceName) &&
                     deviceName != "Offline" &&
                     deviceName != "Android Device" &&
                     (status == "Connected" || status == Localization.LanguageManager.GetString("Str.Connect.Connected")));

                if (actuallyConnected && !string.IsNullOrWhiteSpace(deviceName))
                {
                    panelConnected.Visibility = Visibility.Visible;
                    panelOtherStatus.Visibility = Visibility.Collapsed;
                    txtDeviceName.Text = deviceName;
                    txtConnectedText.Text = status;
                    try
                    {
                        if (new System.Windows.Media.BrushConverter().ConvertFromString(dotColorHex) is System.Windows.Media.Brush b)
                            dotConnected.Fill = b;
                    }
                    catch { }
                }
                else
                {
                    panelConnected.Visibility = Visibility.Collapsed;
                    panelOtherStatus.Visibility = Visibility.Visible;
                    txtConnectionState.Text = status;
                    try
                    {
                        if (new System.Windows.Media.BrushConverter().ConvertFromString(dotColorHex) is System.Windows.Media.Brush b)
                            dotConnection.Fill = b;
                    }
                    catch { }
                }
            });
        }

        private void DeviceControlSidebar_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyVersionInfo();
        }

        public void SetStatus(string msg) => SetProcessing(false, msg);

        public void SetProcessing(bool isProcessing, string msg, bool isError = false)
        {
            if (Dispatcher.CheckAccess())
            {
                ApplyProcessingUI(isProcessing, msg, isError);
            }
            else
            {
                Dispatcher.InvokeAsync(() => ApplyProcessingUI(isProcessing, msg, isError),
                    System.Windows.Threading.DispatcherPriority.DataBind);
            }
        }

        private void ApplyProcessingUI(bool isProcessing, string msg, bool isError)
        {
            if (pb_sidebar != null)
            {
                pb_sidebar.Visibility = isProcessing ? Visibility.Visible : Visibility.Collapsed;
            }

            if (txt_status != null && txt_status.Text != msg)
            {
                txt_status.Text = msg;
            }

            var color = isError
                ? (System.Windows.Media.Brush)new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44))
                : isProcessing
                    ? (System.Windows.Media.Brush)new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x25, 0x63, 0xEB))
                    : (System.Windows.Media.Brush)new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81));

            if (txt_status != null) txt_status.Foreground = color;
            if (dot_status != null) dot_status.Fill = color;
        }

        private async void btn_info_Click(object sender, RoutedEventArgs e)
        {
            SetProcessing(true, "Đang lấy thông tin thiết bị...");
            var snap = await DeviceTelemetryService.GetDeviceSnapshotAsync(ActiveDeviceId);
            UpdateDeviceInfoCard(snap);
            SetProcessing(false, "✓ Lấy info thành công");
            string info = DeviceTelemetryService.FormatSnapshotInfo(snap);
            MessageBox.Show(info, Localization.LanguageManager.GetString("Str.Action.Info"), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public void UpdateDeviceInfoCard(DeviceSnapshot snap)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (snap == null || (string.IsNullOrEmpty(snap.Model) && string.IsNullOrEmpty(snap.Brand)))
                {
                    cardDeviceInfo.Visibility = Visibility.Collapsed;
                    return;
                }
                txtCardModel.Text = snap.DisplayModel;
                txtCardAndroid.Text = $"Android {snap.AndroidVersion} · API {snap.ApiLevel}"
                                    + (string.IsNullOrEmpty(snap.SocChip) ? "" : $" · {snap.SocChip}");
                txtCardId.Text = $"ID: {snap.AndroidId}";
                txtCardBattery.Text = snap.BatteryLevel;
                txtCardIp.Text = snap.BestIp;
                cardDeviceInfo.Visibility = Visibility.Visible;
            });
        }

        public void ClearDeviceInfoCard()
            => Dispatcher.InvokeAsync(() => cardDeviceInfo.Visibility = Visibility.Collapsed);

        private void btn_fit_screen_Click(object sender, RoutedEventArgs e)
        {
            RequestAutoFit?.Invoke();
            SetProcessing(false, Localization.LanguageManager.GetString("Str.Status.Done"));
        }

        private async void btn_power_Click(object sender, RoutedEventArgs e)
        {
            await AdbInputService.PowerAsync(ActiveDeviceId);
            SetProcessing(false, Localization.LanguageManager.GetString("Str.Action.Power") + " ✓");
        }

        private async void btn_reboot_Click(object sender, RoutedEventArgs e)
        {
            string confirmMsg = Localization.LanguageManager.GetString("Str.Dialog.RebootConfirm");
            string title = Localization.LanguageManager.GetString("Str.Action.Reboot");

            if (MessageBox.Show(confirmMsg, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                SetProcessing(true, Localization.LanguageManager.GetString("Str.Status.Rebooting"));
                await AdbInputService.RebootAsync(ActiveDeviceId);
            }
        }

        private async void btn_screenshot_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(ActiveDeviceId))
            {
                SetProcessing(false, Localization.LanguageManager.GetString("Str.Status.NotConnected"), isError: true);
                return;
            }

            SetProcessing(true, Localization.LanguageManager.GetString("Str.Status.Capturing"));
            string savedPath = await AdbMediaService.TakeScreenshotAsync(ActiveDeviceId);
            SetProcessing(false, Localization.LanguageManager.GetString("Str.Status.Done"));
            string? folder = Path.GetDirectoryName(savedPath);
            if (!string.IsNullOrEmpty(folder))
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true }); } catch { }
            }
        }

        private void btn_send_text_Click(object sender, RoutedEventArgs e) => SendTextFromInput();

        private void txt_input_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SendTextFromInput();
            }
        }

        private void SendTextFromInput()
        {
            string text = txt_input.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(text)) return;
            RequestPasteToDevice?.Invoke(text);
        }

        private async void btn_install_apk_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(ActiveDeviceId))
            {
                SetProcessing(false, Localization.LanguageManager.GetString("Str.Status.NotConnected"), isError: true);
                return;
            }

            var dlg = new OpenFileDialog
            {
                Filter = "Android APK (*.apk)|*.apk|All files (*.*)|*.*",
                Title = Localization.LanguageManager.GetString("Str.Action.InstallApk")
            };
            if (dlg.ShowDialog() == true)
            {
                btn_install_apk.IsEnabled = false;
                try
                {
                    string apkName = Path.GetFileName(dlg.FileName) ?? "APK";
                    SetProcessing(true, $"Đang cài {apkName}...");

                    var result = await AdbPackageService.InstallApkDetailedAsync(ActiveDeviceId, dlg.FileName, s =>
                    {
                        SetProcessing(true, s);
                    });

                    if (result.Success)
                    {
                        SetProcessing(false, Localization.LanguageManager.GetString("Str.Status.InstallSuccess"));
                    }
                    else
                    {
                        SetProcessing(false, string.Format(Localization.LanguageManager.GetString("Str.Status.InstallFailed"), result.Message), isError: true);
                    }
                }
                catch (Exception ex)
                {
                    SetProcessing(false, $"Lỗi: {ex.Message}", isError: true);
                }
                finally
                {
                    btn_install_apk.IsEnabled = true;
                }
            }
        }

        private void btn_proxy_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(ActiveDeviceId))
            {
                SetProcessing(false, Localization.LanguageManager.GetString("Str.Status.NotConnected"), isError: true);
                return;
            }

            var dlg = new ProxyDialog(ActiveDeviceId, Window.GetWindow(this));
            dlg.ShowDialog();
        }

        private void btn_adb_cmd_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(ActiveDeviceId))
            {
                SetProcessing(false, Localization.LanguageManager.GetString("Str.Status.NotConnected"), isError: true);
                return;
            }

            var dlg = new AdbConsoleDialog(ActiveDeviceId, Window.GetWindow(this));
            dlg.ShowDialog();
        }

        private async void btn_rotate_ip_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(ActiveDeviceId))
            {
                SetProcessing(false, Localization.LanguageManager.GetString("Str.Status.NotConnected"), isError: true);
                return;
            }

            btn_rotate_ip.IsEnabled = false;
            try
            {
                SetProcessing(true, Localization.LanguageManager.GetString("Str.Status.RotatingIp"));
                await DeviceNetworkService.RotateAirplaneModeAsync(ActiveDeviceId);
                SetProcessing(false, "IP ✓");
            }
            catch (Exception ex)
            {
                SetProcessing(false, $"Lỗi: {ex.Message}", isError: true);
            }
            finally
            {
                btn_rotate_ip.IsEnabled = true;
            }
        }

        private async void btn_nav_menu_Click(object sender, RoutedEventArgs e)
            => await AdbInputService.SendKeyAsync(ActiveDeviceId, 187);

        private async void btn_nav_home_Click(object sender, RoutedEventArgs e)
            => await AdbInputService.SendKeyAsync(ActiveDeviceId, 3);

        private async void btn_nav_back_Click(object sender, RoutedEventArgs e)
            => await AdbInputService.SendKeyAsync(ActiveDeviceId, 4);

        private async void btn_check_update_Click(object sender, RoutedEventArgs e)
        {
            btn_check_update.IsEnabled = false;
            SetStatus(Localization.LanguageManager.GetString("Str.Update.Checking"));

            try
            {
                string url = Singleton.Setting.Setting.UpdateManifestUrl;
                if (string.IsNullOrWhiteSpace(url))
                {
                    url = AppPaths.DefaultManifestUrl;
                }

                var manifest = await App.UpdateService.CheckForUpdateAsync(url);
                if (manifest != null)
                {
                    SetStatus($"v{manifest.Version} ✓");
                    var dlg = new UpdateDialog(manifest, App.UpdateService)
                    {
                        Owner = Window.GetWindow(this)
                    };
                    dlg.ShowDialog();
                }
                else
                {
                    string currentVer = Update.UpdateService.CurrentVersion.ToString(3);
                    string upToDateText = Localization.LanguageManager.GetString("Str.Update.UpToDate");
                    SetStatus($"{upToDateText} ({currentVer}) ✓");
                }
            }
            catch (Exception ex)
            {
                SetStatus($"Update: {ex.Message}");
            }
            finally
            {
                btn_check_update.IsEnabled = true;
            }
        }
    }
}

