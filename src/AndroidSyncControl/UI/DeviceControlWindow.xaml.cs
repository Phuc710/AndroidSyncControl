using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AndroidSyncControl.Services.Adb;
using AndroidSyncControl.Services.Device;
using AndroidSyncControl.UI.Helpers;
using TqkLibrary.AdbDotNet;
using TqkLibrary.Scrcpy;
using TqkLibrary.Scrcpy.Configs;
using TqkLibrary.Scrcpy.Enums;
using TqkLibrary.Scrcpy.Interfaces;

namespace AndroidSyncControl.UI
{
    public partial class DeviceControlWindow : Window
    {
        private readonly string? _requestedTargetSerial;
        private string _activeDeviceId = string.Empty;
        private string _activeDeviceModel = string.Empty;
        private int _deviceScreenWidth = 720;
        private int _deviceScreenHeight = 1280;

        private readonly object _sessionLock = new object();
        private Scrcpy? _scrcpy;
        private ScrcpyUiView? _scrcpyUiView;
        private CancellationTokenSource? _sessionCts;
        private bool _isClosing = false;
        private bool _isManualConnecting = false;

        private static readonly string _logPath =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "debug_scrcpy.log");

        private double DeviceAspectRatio =>
            _deviceScreenHeight > 0 ? (double)_deviceScreenWidth / _deviceScreenHeight : 9.0 / 16.0;

        public DeviceControlWindow(string? targetSerial = null)
        {
            InitializeComponent();
            _requestedTargetSerial = targetSerial;
            this.Loaded += DeviceControlWindow_Loaded;
            this.Closed += DeviceControlWindow_Closed;
        }

        public void SwitchDevice(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return;
            Log($"DeviceControlWindow switching to: {serial}");
            _ = ConnectToDeviceAsync(serial);
        }

        private void Log(string msg) =>
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss.fff}] [DeviceControlWindow] {msg}\r\n"); }
                catch { }
            });

        private void DeviceControlWindow_Loaded(object sender, RoutedEventArgs e)
        {
            Log("DeviceControlWindow_Loaded fired (Native TqkLibrary.Scrcpy.Wpf mode)");

            // Enforce canonical ADB path (KR-01) so TqkLibrary.Scrcpy never spawns a mismatched ADB daemon
            Adb.AdbPath = AndroidToolchain.AdbPath;

            this.Title = $"AndroidSyncControl {Controls.DeviceControlSidebar.GetDisplayVersion()}";

            deviceSidebar.GetCurrentDeviceId = () => _activeDeviceId;
            deviceSidebar.RequestAutoFit = AutoFitWindowToDevice;
            deviceSidebar.RequestFocusScrcpy = FocusScrcpy;
            deviceSidebar.RequestPasteScrcpy = TriggerScrcpyPaste;
            deviceSidebar.RequestPasteToDevice = (txt) => PasteClipboardToDevice(txt);

            this.PreviewKeyDown += Window_PreviewKeyDown;
            Localization.LanguageManager.LanguageChanged += OnLanguageChanged;

            // Ensure no legacy external scrcpy.exe process is running on this device
            DeviceConnectionSupervisor.Instance.EmbedScrcpyAction = null;
            _ = Task.Run(() => DeviceConnectionSupervisor.Instance.KillScrcpy());

            _ = ConnectToDeviceAsync(_requestedTargetSerial);
        }

        private void DeviceControlWindow_Closed(object? sender, EventArgs e)
        {
            Log("DeviceControlWindow_Closed fired");
            _isClosing = true;
            Localization.LanguageManager.LanguageChanged -= OnLanguageChanged;
            DetachAndDisposeSession();
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            // Native WPF ScrcpyControl stretches automatically with layout; no Win32 MoveWindow needed.
        }

        private void OnLanguageChanged()
        {
            if (!string.IsNullOrEmpty(_activeDeviceId) && _scrcpy?.IsConnected == true)
            {
                deviceSidebar.UpdateConnectionStatus(
                    string.IsNullOrEmpty(_activeDeviceModel) ? _activeDeviceId : _activeDeviceModel,
                    Localization.LanguageManager.GetString("Str.Connect.Connected"),
                    "#10B981",
                    true);
            }
        }

        #region Native TqkLibrary.Scrcpy.Wpf Session Management

        private void DetachAndDisposeSession()
        {
            CancellationTokenSource? oldCts;
            Scrcpy? oldScrcpy;
            ScrcpyUiView? oldUiView;

            lock (_sessionLock)
            {
                oldCts = _sessionCts;
                _sessionCts = null;
                oldScrcpy = _scrcpy;
                _scrcpy = null;
                oldUiView = _scrcpyUiView;
                _scrcpyUiView = null;
            }

            try { oldCts?.Cancel(); } catch { }
            try { oldCts?.Dispose(); } catch { }

            if (oldScrcpy != null)
            {
                try { oldScrcpy.OnDisconnect -= Scrcpy_OnDisconnect; } catch { }
                try { oldScrcpy.Control.OnClipboardReceived -= Control_OnClipboardReceived; } catch { }
            }

            // CRITICAL (from upstream tqk2811/AndroidSyncControl):
            // Null out ScrcpyControl bindings on the UI thread BEFORE disposing Scrcpy/ScrcpyUiView
            // so CompositionTarget.Rendering never touches a disposed native handle.
            void DetachBindings()
            {
                if (scrcpyView != null)
                {
                    scrcpyView.ScrcpyUiView = null;
                    scrcpyView.Control = null;
                }
                if (scrcpyHostContainer != null)
                {
                    scrcpyHostContainer.Visibility = Visibility.Collapsed;
                }
            }

            if (Dispatcher.CheckAccess())
                DetachBindings();
            else
                try { Dispatcher.Invoke(DetachBindings); } catch { }

            if (oldScrcpy != null || oldUiView != null)
            {
                Task.Run(() =>
                {
                    try { oldScrcpy?.Stop(); } catch { }
                    try { oldUiView?.Dispose(); } catch { }
                    try { oldScrcpy?.Dispose(); } catch { }
                });
            }
        }

        private async Task<bool> ConnectToDeviceAsync(string? preferredSerial)
        {
            if (_isClosing) return false;

            DetachAndDisposeSession();

            var cts = new CancellationTokenSource();
            lock (_sessionLock)
            {
                _sessionCts = cts;
            }
            var token = cts.Token;

            await Dispatcher.InvokeAsync(() =>
            {
                overlayPanel.Visibility = Visibility.Visible;
                scrcpyHostContainer.Visibility = Visibility.Collapsed;
                txtStatusTitle.Text = Localization.LanguageManager.GetString("Str.Connect.Title");
                txtStatusDetail.Text = Localization.LanguageManager.GetString("Str.Connect.Connecting");
                ShowSpinnerOverlay(Localization.LanguageManager.GetString("Str.Connect.Connecting"), Color.FromRgb(0x25, 0x63, 0xEB));
                deviceSidebar.UpdateConnectionStatus(null, Localization.LanguageManager.GetString("Str.Connect.Connecting"), "#2563EB", false);
            });

            try
            {
                // 1. Resolve online ADB device
                string targetSerial = preferredSerial ?? string.Empty;
                if (string.IsNullOrWhiteSpace(targetSerial))
                {
                    var devices = await DeviceTelemetryService.GetAllConnectedDevicesAsync();
                    targetSerial = devices.FirstOrDefault() ?? string.Empty;
                }

                if (token.IsCancellationRequested || _isClosing) return false;

                if (string.IsNullOrWhiteSpace(targetSerial))
                {
                    _activeDeviceId = string.Empty;
                    _activeDeviceModel = string.Empty;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        txtStatusTitle.Text = Localization.LanguageManager.GetString("Str.Connect.Title");
                        txtStatusDetail.Text = Localization.LanguageManager.GetString("Str.Connect.Detail");
                        overlayPanel.Visibility = Visibility.Visible;
                        ShowConnectButtonOverlay("Str.Connect.BtnConnect", "\uE839");
                        deviceSidebar.UpdateConnectionStatus(null, Localization.LanguageManager.GetString("Str.Connect.Searching"), "#2563EB", false);
                    });
                    return false;
                }

                _activeDeviceId = targetSerial;

                // Fetch device model in parallel with scrcpy connect
                var modelTask = Task.Run(async () =>
                {
                    try { return await DeviceTelemetryService.GetDeviceModelAsync(targetSerial); }
                    catch { return string.Empty; }
                }, token);

                // 2. Connect using native TqkLibrary.Scrcpy (same architecture as upstream tqk2811/AndroidSyncControl)
                Log($"Connecting TqkLibrary.Scrcpy to '{targetSerial}' via ADB '{AndroidToolchain.AdbPath}'");

                var scrcpy = new Scrcpy(targetSerial);
                var uiView = scrcpy.InitScrcpyUiView();
                scrcpy.OnDisconnect += Scrcpy_OnDisconnect;
                scrcpy.Control.OnClipboardReceived += Control_OnClipboardReceived;

                lock (_sessionLock)
                {
                    if (token.IsCancellationRequested || _isClosing)
                    {
                        scrcpy.OnDisconnect -= Scrcpy_OnDisconnect;
                        scrcpy.Control.OnClipboardReceived -= Control_OnClipboardReceived;
                        uiView.Dispose();
                        scrcpy.Dispose();
                        return false;
                    }
                    _scrcpy = scrcpy;
                    _scrcpyUiView = uiView;
                }

                bool connected = await Task.Factory.StartNew(() =>
                {
                    var deployConfig = new ScrcpyDeployConfig
                    {
                        AdbPath = AndroidToolchain.AdbPath,
                        ScrcpyServerAndroidPath = "/sdcard/scrcpy-server-AndroidSyncControl-{ver}.jar",
                        ConnectionTimeout = 10000
                    };

                    string bundledJar = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scrcpy-server.jar");
                    if (File.Exists(bundledJar))
                    {
                        deployConfig.ScrcpyServerPath = bundledJar;
                    }

                    var config = new ScrcpyConfig
                    {
                        ClientConfig = new ClientConfig
                        {
                            HwType = FFmpegAVHWDeviceType.AV_HWDEVICE_TYPE_NONE,
                            IsUseD3D11ForConvert = false,
                            IsUseD3D11ForUiRender = true,
                            Filter = D3D11Filter.D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT
                        },
                        DeployConfig = deployConfig,
                        ServerConfig = new ScrcpyServerConfig
                        {
                            AudioConfig = new AudioConfig { IsAudio = false },
                            IsControl = true,
                            AndroidConfig = new AndroidConfig
                            {
                                PowerOn = true,
                                PowerOffOnClose = false,
                                ShowTouches = false,
                                StayAwake = true
                            },
                            VideoConfig = new VideoConfig
                            {
                                MaxFps = 60,
                                CaptureOrientation = CaptureOrientations.Orient0,
                                CaptureOrientationLock = CaptureOrientationLock.LockedValue
                            },
                            Cleanup = true,
                            VideoSource = VideoSource.Display,
                            LogLevel = LogLevel.Info,
                            ClipboardAutosync = true,
                            MaxSize = 1024
                        }
                    };

                    return scrcpy.Connect(config);
                }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                if (token.IsCancellationRequested || _isClosing)
                {
                    DetachAndDisposeSession();
                    return false;
                }

                if (!connected)
                {
                    Log($"TqkLibrary.Scrcpy.Connect failed for '{targetSerial}'");
                    DetachAndDisposeSession();
                    await Dispatcher.InvokeAsync(() =>
                    {
                        txtStatusTitle.Text = Localization.LanguageManager.GetString("Str.Connect.Disconnected");
                        txtStatusDetail.Text = Localization.LanguageManager.GetString("Str.Connect.Detail");
                        overlayPanel.Visibility = Visibility.Visible;
                        ShowConnectButtonOverlay("Str.Connect.BtnRetry", "\uE72C");
                        deviceSidebar.UpdateConnectionStatus(null, Localization.LanguageManager.GetString("Str.Connect.Disconnected"), "#EF4444", false);
                    });
                    return false;
                }

                // 3. Connected! Read real screen size & mount native WPF ScrcpyControl
                string model = await modelTask;
                if (string.IsNullOrWhiteSpace(model))
                {
                    model = !string.IsNullOrWhiteSpace(scrcpy.DeviceName) ? scrcpy.DeviceName : "Android Device";
                }
                _activeDeviceModel = model;

                var screenSize = scrcpy.ScreenSize;
                if (screenSize.Width > 0 && screenSize.Height > 0)
                {
                    _deviceScreenWidth = screenSize.Width;
                    _deviceScreenHeight = screenSize.Height;
                }

                Log($"Connected '{model}' ({targetSerial}), ScreenSize={_deviceScreenWidth}x{_deviceScreenHeight}");

                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isClosing || token.IsCancellationRequested) return;

                    scrcpyView.Control = scrcpy.Control;
                    scrcpyView.ScrcpyUiView = uiView;

                    overlayPanel.Visibility = Visibility.Collapsed;
                    scrcpyHostContainer.Visibility = Visibility.Visible;

                    this.Title = $"AndroidSyncControl - {model} ({targetSerial})";
                    deviceSidebar.GetCurrentDeviceId = () => _activeDeviceId;
                    deviceSidebar.UpdateConnectionStatus(
                        model,
                        Localization.LanguageManager.GetString("Str.Connect.Connected"),
                        "#10B981",
                        true);

                    AutoFitWindowToDevice();
                });

                // Non-blocking device info card refresh
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var snap = await DeviceTelemetryService.GetDeviceSnapshotAsync(targetSerial);
                        deviceSidebar.UpdateDeviceInfoCard(snap);
                    }
                    catch { }
                }, token);

                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                Log($"ConnectToDeviceAsync error: {ex}");
                DetachAndDisposeSession();
                await Dispatcher.InvokeAsync(() =>
                {
                    txtStatusTitle.Text = Localization.LanguageManager.GetString("Str.Connect.Disconnected");
                    txtStatusDetail.Text = ex.Message;
                    overlayPanel.Visibility = Visibility.Visible;
                    ShowConnectButtonOverlay("Str.Connect.BtnRetry", "\uE72C");
                    deviceSidebar.UpdateConnectionStatus(null, Localization.LanguageManager.GetString("Str.Connect.Disconnected"), "#EF4444", false);
                });
                return false;
            }
        }

        private void Scrcpy_OnDisconnect(ScrcpyDisconnectSource source)
        {
            if (source != ScrcpyDisconnectSource.Video || _isClosing) return;

            Log($"Scrcpy disconnected (source={source}) for '{_activeDeviceId}'");
            string serialToReconnect = _activeDeviceId;

            Dispatcher.InvokeAsync(() =>
            {
                if (_isClosing) return;
                DetachAndDisposeSession();
                txtStatusTitle.Text = Localization.LanguageManager.GetString("Str.Connect.Disconnected");
                txtStatusDetail.Text = Localization.LanguageManager.GetString("Str.Connect.Detail");
                overlayPanel.Visibility = Visibility.Visible;
                ShowConnectButtonOverlay("Str.Connect.BtnRetry", "\uE72C");
                deviceSidebar.UpdateConnectionStatus(null, Localization.LanguageManager.GetString("Str.Connect.Disconnected"), "#94A3B8", false);
            });

            // Auto-reconnect once device returns online
            if (!string.IsNullOrEmpty(serialToReconnect))
            {
                _ = Task.Run(async () =>
                {
                    for (int attempt = 0; attempt < 20 && !_isClosing; attempt++)
                    {
                        await Task.Delay(1500);
                        if (_isClosing) return;
                        try
                        {
                            var online = await DeviceTelemetryService.GetAllConnectedDevicesAsync();
                            if (online.Any(d => d.Equals(serialToReconnect, StringComparison.OrdinalIgnoreCase)))
                            {
                                // Only reconnect if user hasn't already connected manually
                                if (_scrcpy == null)
                                {
                                    await ConnectToDeviceAsync(serialToReconnect);
                                }
                                return;
                            }
                        }
                        catch { }
                    }
                });
            }
        }

        private void Control_OnClipboardReceived(IControl control, string data)
        {
            if (_isClosing || string.IsNullOrEmpty(data)) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { Clipboard.SetText(data); } catch { }
                deviceSidebar.SetInputText(data);
            }));
        }

        #endregion

        #region Keyboard, Clipboard & Window Fit

        private bool IsTextInputActive()
        {
            var focused = Keyboard.FocusedElement;
            return focused is System.Windows.Controls.TextBox || focused is System.Windows.Controls.PasswordBox;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            bool isCtrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

            if ((e.Key == Key.F && isCtrl) || e.Key == Key.F11)
            {
                AutoFitWindowToDevice();
                e.Handled = true;
                return;
            }

            if (!IsTextInputActive() && isCtrl)
            {
                if (e.Key == Key.V)
                {
                    e.Handled = true;
                    PasteClipboardToDevice();
                    return;
                }
                if (e.Key == Key.A)
                {
                    e.Handled = true;
                    SelectAllOnDevice();
                    return;
                }
                if (e.Key == Key.C)
                {
                    e.Handled = true;
                    CopyFromDevice();
                    return;
                }
                if (e.Key == Key.X)
                {
                    e.Handled = true;
                    CutOnDevice();
                    return;
                }
            }
        }

        private string SafeGetClipboardText()
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    if (Clipboard.ContainsText())
                        return Clipboard.GetText() ?? string.Empty;
                    return string.Empty;
                }
                catch
                {
                    Thread.Sleep(30);
                }
            }
            return string.Empty;
        }

        private void SafeSetClipboardText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    Clipboard.SetText(text);
                    return;
                }
                catch
                {
                    Thread.Sleep(30);
                }
            }
        }

        public async void PasteClipboardToDevice(string? explicitText = null)
        {
            try
            {
                bool fromInputBox = !string.IsNullOrEmpty(explicitText);
                string text = fromInputBox ? explicitText! : SafeGetClipboardText();

                if (string.IsNullOrEmpty(text))
                {
                    deviceSidebar.SetStatus(Localization.LanguageManager.GetString("Str.Status.EmptyClipboard"));
                    return;
                }

                if (string.IsNullOrEmpty(_activeDeviceId))
                {
                    deviceSidebar.SetStatus(Localization.LanguageManager.GetString("Str.Status.NotConnected"));
                    return;
                }

                if (!fromInputBox)
                    deviceSidebar.SetInputText(text);

                deviceSidebar.SetStatus(Localization.LanguageManager.GetString("Str.Status.Pasting"));

                // Match upstream TqkLibrary.Scrcpy.Wpf (ScrcpyControl.xaml.cs):
                // Control.SetClipboard(text, paste: true) sets Android clipboard and injects PASTE directly over scrcpy control socket.
                bool pasted = false;
                var ctrl = _scrcpy?.Control;
                if (ctrl != null && _scrcpy?.IsConnected == true)
                {
                    pasted = await Task.Run(() => ctrl.SetClipboard(text, true));
                }

                if (!pasted)
                {
                    await AdbInputService.DirectClipboardPasteAsync(_activeDeviceId, text);
                }

                deviceSidebar.SetStatus(Localization.LanguageManager.GetString("Str.Status.Done"));
                FocusScrcpy();
            }
            catch (Exception ex)
            {
                deviceSidebar.SetStatus($"Error: {ex.Message}");
                Log($"PasteClipboardToDevice error: {ex.Message}");
            }
        }

        public void SelectAllOnDevice()
        {
            if (string.IsNullOrEmpty(_activeDeviceId))
            {
                deviceSidebar.SetStatus(Localization.LanguageManager.GetString("Str.Status.NotConnected"));
                return;
            }

            var ctrl = _scrcpy?.Control;
            if (ctrl != null && _scrcpy?.IsConnected == true)
            {
                ctrl.InjectKeycode(AndroidKeyEventAction.ACTION_DOWN, AndroidKeyCode.AKEYCODE_A, 0, AndroidKeyEventMeta.META_CTRL_LEFT_ON);
                ctrl.InjectKeycode(AndroidKeyEventAction.ACTION_UP, AndroidKeyCode.AKEYCODE_A, 0, AndroidKeyEventMeta.META_CTRL_LEFT_ON);
            }
            else
            {
                _ = Task.Run(async () =>
                {
                    try { await AdbExecutor.RunAdbAsync(_activeDeviceId, "shell input keyevent 29 --meta 4096", 1500); }
                    catch { }
                });
            }
            deviceSidebar.SetStatus(Localization.LanguageManager.GetString("Str.Status.SelectAll"));
        }

        public async void CopyFromDevice()
        {
            if (string.IsNullOrEmpty(_activeDeviceId))
            {
                deviceSidebar.SetStatus(Localization.LanguageManager.GetString("Str.Status.NotConnected"));
                return;
            }

            try
            {
                // Match upstream TqkLibrary.Scrcpy.Wpf: await Control.GetClipboardAsync(CopyKey.Copy)
                string text = string.Empty;
                var ctrl = _scrcpy?.Control;
                if (ctrl != null && _scrcpy?.IsConnected == true)
                {
                    text = await ctrl.GetClipboardAsync(CopyKey.Copy) ?? string.Empty;
                }
                else
                {
                    await AdbExecutor.RunAdbAsync(_activeDeviceId, "shell input keyevent 31 --meta 4096", 1500);
                    await Task.Delay(120);
                    text = SafeGetClipboardText();
                }

                if (!string.IsNullOrEmpty(text))
                {
                    SafeSetClipboardText(text);
                    deviceSidebar.SetInputText(text);
                }
                deviceSidebar.SetStatus(Localization.LanguageManager.GetString("Str.Status.Copied"));
            }
            catch (Exception ex)
            {
                Log($"CopyFromDevice error: {ex.Message}");
            }
        }

        public async void CutOnDevice()
        {
            if (string.IsNullOrEmpty(_activeDeviceId)) return;

            try
            {
                // Match upstream TqkLibrary.Scrcpy.Wpf: await Control.GetClipboardAsync(CopyKey.Cut)
                string text = string.Empty;
                var ctrl = _scrcpy?.Control;
                if (ctrl != null && _scrcpy?.IsConnected == true)
                {
                    text = await ctrl.GetClipboardAsync(CopyKey.Cut) ?? string.Empty;
                }
                else
                {
                    await AdbExecutor.RunAdbAsync(_activeDeviceId, "shell input keyevent 52 --meta 4096", 1500);
                    await Task.Delay(120);
                    text = SafeGetClipboardText();
                }

                if (!string.IsNullOrEmpty(text))
                {
                    SafeSetClipboardText(text);
                    deviceSidebar.SetInputText(text);
                }
            }
            catch (Exception ex)
            {
                Log($"CutOnDevice error: {ex.Message}");
            }
        }

        public void FocusScrcpy()
        {
            try
            {
                scrcpyView?.Focus();
            }
            catch { }
        }

        public void TriggerScrcpyPaste()
        {
            PasteClipboardToDevice();
        }

        public void AutoFitWindowToDevice()
        {
            if (this.WindowState == WindowState.Minimized) return;

            if (_scrcpy != null && _scrcpy.IsConnected)
            {
                var sz = _scrcpy.ScreenSize;
                if (sz.Width > 0 && sz.Height > 0)
                {
                    _deviceScreenWidth = sz.Width;
                    _deviceScreenHeight = sz.Height;
                }
            }

            var workArea = SystemParameters.WorkArea;
            double maxWindowHeight = workArea.Height * 0.92;
            double maxWindowWidth = workArea.Width * 0.95;

            double targetH = this.ActualHeight > 400 ? this.ActualHeight : 780;
            if (targetH > maxWindowHeight) targetH = maxWindowHeight;
            if (targetH < 620) targetH = 620;

            double chromeH = 39;
            double chromeW = 16;
            if (this.ActualHeight > 0 && mainGrid.ActualHeight > 0)
            {
                double diffH = this.ActualHeight - mainGrid.ActualHeight;
                if (diffH > 10 && diffH < 80) chromeH = diffH;
            }
            if (this.ActualWidth > 0 && mainGrid.ActualWidth > 0)
            {
                double diffW = this.ActualWidth - mainGrid.ActualWidth;
                if (diffW >= 0 && diffW < 40) chromeW = diffW;
            }

            double contentHeight = targetH - chromeH;
            if (contentHeight < 400) contentHeight = 400;

            double ratio = DeviceAspectRatio;
            if (ratio <= 0.1 || ratio > 10.0) ratio = 9.0 / 16.0;

            double sidebarW = 185;
            double idealPhoneW = contentHeight * ratio;

            if (idealPhoneW + sidebarW + chromeW > maxWindowWidth)
            {
                idealPhoneW = maxWindowWidth - sidebarW - chromeW;
                contentHeight = idealPhoneW / ratio;
                targetH = contentHeight + chromeH;
            }

            double targetW = Math.Round(idealPhoneW + sidebarW + chromeW);

            if (this.WindowState == WindowState.Maximized)
            {
                this.WindowState = WindowState.Normal;
            }

            this.Width = targetW;
            this.Height = Math.Round(targetH);

            if (this.Left + this.Width > workArea.Right)
            {
                this.Left = Math.Max(workArea.Left, workArea.Right - this.Width);
            }
            if (this.Top + this.Height > workArea.Bottom)
            {
                this.Top = Math.Max(workArea.Top, workArea.Bottom - this.Height);
            }
        }

        #endregion

        #region Overlay UI Helpers

        private async void BtnConnectNow_Click(object sender, RoutedEventArgs e)
        {
            if (_isManualConnecting) return;
            _isManualConnecting = true;
            try
            {
                string? targetSerial = !string.IsNullOrEmpty(_requestedTargetSerial)
                    ? _requestedTargetSerial
                    : _activeDeviceId;

                Log($"Manual connect button clicked (target='{targetSerial}')");
                await ConnectToDeviceAsync(targetSerial);
            }
            finally
            {
                _isManualConnecting = false;
            }
        }

        private void ShowSpinnerOverlay(string stateText, Color spinnerColor)
        {
            statusPill.Visibility = Visibility.Visible;
            btnConnectNow.Visibility = Visibility.Collapsed;
            progressBarStatus.Visibility = Visibility.Visible;
            statusDot.Visibility = Visibility.Collapsed;
            spinnerBrush.Color = spinnerColor;
            txtStatusState.Text = stateText;
        }

        private void ShowConnectButtonOverlay(string labelKey, string iconGlyph)
        {
            statusPill.Visibility = Visibility.Collapsed;
            btnConnectNow.Visibility = Visibility.Visible;
            btnConnectNow.IsEnabled = true;
            txtConnectBtnLabel.Text = Localization.LanguageManager.GetString(labelKey);
            txtConnectBtnIcon.Text = iconGlyph;
        }

        #endregion
    }
}
