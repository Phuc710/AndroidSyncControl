using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Services.Device;

namespace AndroidSyncControl.UI.Helpers
{
    public enum ConnectionState
    {
        Initializing,
        Searching,
        DeviceDetected,
        Connecting,
        Connected,
        ConnectionLost,
        Reconnecting,
        AdbUnavailable
    }

    public class ConnectionStateChangedEventArgs : EventArgs
    {
        public ConnectionState State { get; set; }
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public int Attempt { get; set; } = 0;
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>
    /// High-performance connection supervisor for Android devices and scrcpy screen mirroring.
    /// Handles event-driven device tracking, zero-latency window embedding, and auto-reconnection.
    /// </summary>
    public sealed class DeviceConnectionSupervisor : IDisposable
    {
        private static readonly Lazy<DeviceConnectionSupervisor> _instance =
            new Lazy<DeviceConnectionSupervisor>(() => new DeviceConnectionSupervisor());
        public static DeviceConnectionSupervisor Instance => _instance.Value;

        public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;
        public event EventHandler<(int width, int height)>? DeviceResolutionChanged;
        public event EventHandler? AttachedDevicesChanged;

        private ConnectionState _currentState = ConnectionState.Initializing;
        public ConnectionState CurrentState => _currentState;

        public string ActiveDeviceId { get; private set; } = string.Empty;
        public string ActiveDeviceModel { get; private set; } = string.Empty;

        public int DeviceScreenWidth { get; private set; } = 720;
        public int DeviceScreenHeight { get; private set; } = 1280;
        public double DeviceAspectRatio => DeviceScreenHeight > 0 ? (double)DeviceScreenWidth / DeviceScreenHeight : 9.0 / 16.0;

        private CancellationTokenSource? _cts;
        private Task? _supervisorTask;
        private readonly AutoResetEvent _reconnectSignal = new AutoResetEvent(false);

        // Track-devices background listener
        private Process? _trackProc;
        private readonly HashSet<string> _attachedDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _deviceLock = new object();
        private readonly AutoResetEvent _deviceChangedSignal = new AutoResetEvent(false);

        // Scrcpy process supervisor
        private Process? _scrcpyProc;
        private IntPtr _scrcpyHwnd = IntPtr.Zero;
        private readonly object _scrcpyLock = new object();

        // Window Embedding Delegate
        public Func<IntPtr, bool>? EmbedScrcpyAction { get; set; }
        public IntPtr ScrcpyHwnd => _scrcpyHwnd;

        private DeviceConnectionSupervisor() { }

        public void Start()
        {
            if (_cts != null && !_cts.IsCancellationRequested) return;

            _cts = new CancellationTokenSource();
            _supervisorTask = Task.Run(() => SupervisorLoopAsync(_cts.Token));
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _reconnectSignal.Set();
                _deviceChangedSignal.Set();
            }
            catch { }

            StopTrackDevices();
            KillScrcpy();
        }

        public void RequestReconnectNow()
        {
            _reconnectSignal.Set();
        }

        /// <summary>
        /// Explicitly probes real ADB devices, refreshes the attached device cache,
        /// kills any stale scrcpy instance, and triggers an immediate connection attempt.
        /// </summary>
        public async Task<bool> ManualConnectAsync(string? preferredSerial = null)
        {
            Log($"ManualConnectAsync triggered (preferred='{preferredSerial}')");
            KillScrcpy();

            try
            {
                var onlineDevices = await DeviceTelemetryService.GetAllConnectedDevicesAsync();

                lock (_deviceLock)
                {
                    _attachedDevices.Clear();
                    foreach (var d in onlineDevices)
                    {
                        if (!string.IsNullOrWhiteSpace(d))
                        {
                            _attachedDevices.Add(d.Trim());
                        }
                    }

                    if (!string.IsNullOrEmpty(preferredSerial) && _attachedDevices.Contains(preferredSerial))
                    {
                        ActiveDeviceId = preferredSerial;
                    }
                    else if (!string.IsNullOrEmpty(ActiveDeviceId) && _attachedDevices.Contains(ActiveDeviceId))
                    {
                        // Keep current active device if still online
                    }
                    else
                    {
                        ActiveDeviceId = _attachedDevices.FirstOrDefault() ?? string.Empty;
                        ActiveDeviceModel = string.Empty;
                    }
                }

                _deviceChangedSignal.Set();
                _reconnectSignal.Set();
                AttachedDevicesChanged?.Invoke(this, EventArgs.Empty);

                return !string.IsNullOrEmpty(ActiveDeviceId);
            }
            catch (Exception ex)
            {
                Log($"ManualConnectAsync error: {ex.Message}");
                ChangeState(ConnectionState.AdbUnavailable, $"ADB Error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Switches active mirroring to a specific device serial and immediately restarts scrcpy.
        /// </summary>
        public void SwitchActiveDevice(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return;
            lock (_deviceLock)
            {
                Log($"SwitchActiveDevice: {serial}");
                bool changed = !serial.Equals(ActiveDeviceId, StringComparison.OrdinalIgnoreCase);
                ActiveDeviceId = serial;
                if (changed)
                {
                    ActiveDeviceModel = string.Empty;
                }
            }

            // Always kill outside _deviceLock to prevent cross-lock deadlock
            KillScrcpy();
            _reconnectSignal.Set();
        }

        private void Log(string msg)
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                File.AppendAllText(Path.Combine(baseDir, "debug_scrcpy.log"), $"[{DateTime.Now:HH:mm:ss.fff}] [Supervisor] {msg}\r\n");
            }
            catch { }
        }

        private void ChangeState(ConnectionState newState, string message = "", int attempt = 0)
        {
            Log($"State -> {newState} (Attempt={attempt}, Msg='{message}', Device='{ActiveDeviceId}')");

            if (_currentState == newState && newState == ConnectionState.Connected)
            {
                return; // Deduplicate connected state
            }

            _currentState = newState;
            StateChanged?.Invoke(this, new ConnectionStateChangedEventArgs
            {
                State = newState,
                DeviceId = ActiveDeviceId,
                DeviceModel = ActiveDeviceModel,
                Attempt = attempt,
                Message = message
            });
        }

        #region Main Supervisor Loop

        private async Task SupervisorLoopAsync(CancellationToken token)
        {
            ChangeState(ConnectionState.Initializing, "Initializing ADB service...");

            // Start track-devices listener
            StartTrackDevices(token);

            int reconnectAttempt = 0;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    // 1. Get current online device (prioritizing existing active device if still attached)
                    string detectedDevice = GetFirstOnlineDevice();

                    if (string.IsNullOrEmpty(detectedDevice))
                    {
                        // Fallback probe in case track-devices is still starting or missed an event
                        detectedDevice = await DeviceTelemetryService.GetActiveDeviceAsync();
                        if (!string.IsNullOrEmpty(detectedDevice))
                        {
                            lock (_deviceLock)
                            {
                                _attachedDevices.Add(detectedDevice);
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(detectedDevice))
                    {
                        ActiveDeviceId = string.Empty;
                        ActiveDeviceModel = string.Empty;
                        reconnectAttempt = 0;

                        ChangeState(ConnectionState.Searching, "Searching for device...");

                        // Event-driven wait: Wait for device plug-in signal, manual retry, or timeout (1500ms max)
                        WaitHandle.WaitAny(new[] { _deviceChangedSignal, _reconnectSignal, token.WaitHandle }, 1500);
                        continue;
                    }

                    ActiveDeviceId = detectedDevice;

                    // If mirroring window is not currently open, hold in DeviceDetected and wait for user request
                    if (EmbedScrcpyAction == null)
                    {
                        reconnectAttempt = 0;
                        ChangeState(ConnectionState.DeviceDetected, $"Found {detectedDevice}");
                        WaitHandle.WaitAny(new[] { _deviceChangedSignal, _reconnectSignal, token.WaitHandle }, 1500);
                        continue;
                    }

                    // 2. Mirroring is requested - start model fetch non-blocking
                    if (string.IsNullOrEmpty(ActiveDeviceModel))
                    {
                        ActiveDeviceModel = "Android Device";
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var model = await DeviceTelemetryService.GetDeviceModelAsync(detectedDevice);
                                if (!string.IsNullOrEmpty(model) && detectedDevice.Equals(ActiveDeviceId, StringComparison.OrdinalIgnoreCase))
                                {
                                    ActiveDeviceModel = model;
                                }
                            }
                            catch { }
                        });
                    }

                    if (reconnectAttempt > 0)
                    {
                        ChangeState(ConnectionState.Reconnecting, $"Reconnecting... (Attempt {reconnectAttempt})", reconnectAttempt);
                    }
                    else
                    {
                        ChangeState(ConnectionState.Connecting, $"Connecting to {ActiveDeviceModel}...");
                    }

                    // 3. Launch scrcpy with zero-latency window embedding
                    DateTime launchTime = DateTime.UtcNow;
                    var scrcpyResult = await LaunchScrcpyAsync(ActiveDeviceId, ActiveDeviceModel, token);

                    if (scrcpyResult.Success)
                    {
                        reconnectAttempt = 0;
                        ChangeState(ConnectionState.Connected, "Connected");

                        // Monitor active session until scrcpy exits or device disconnects
                        await MonitorActiveSessionAsync(ActiveDeviceId, token);
                    }
                    else
                    {
                        // Scrcpy launch failed or exited immediately
                        reconnectAttempt++;
                        double runSeconds = (DateTime.UtcNow - launchTime).TotalSeconds;
                        string errText = scrcpyResult.ErrorMessage ?? string.Empty;

                        bool isDeviceMissingError =
                            errText.Contains("Could not find ADB device", StringComparison.OrdinalIgnoreCase) ||
                            errText.Contains("device offline", StringComparison.OrdinalIgnoreCase) ||
                            errText.Contains("device not found", StringComparison.OrdinalIgnoreCase);

                        bool isEncoderError =
                            errText.Contains("MediaCodec", StringComparison.OrdinalIgnoreCase) ||
                            errText.Contains("CodecException", StringComparison.OrdinalIgnoreCase) ||
                            errText.Contains("Encoder exception", StringComparison.OrdinalIgnoreCase) ||
                            errText.Contains("Capture/encoding error", StringComparison.OrdinalIgnoreCase) ||
                            errText.Contains("IllegalArgumentException", StringComparison.OrdinalIgnoreCase);

                        if (isDeviceMissingError)
                        {
                            // Refresh real ADB devices immediately so stale/corrupt serials are purged
                            Log($"Device '{ActiveDeviceId}' reported missing by scrcpy. Refreshing real ADB device list.");
                            var freshDevices = await DeviceTelemetryService.GetAllConnectedDevicesAsync();
                            lock (_deviceLock)
                            {
                                _attachedDevices.Clear();
                                foreach (var d in freshDevices) _attachedDevices.Add(d);
                                if (!_attachedDevices.Contains(ActiveDeviceId))
                                {
                                    ActiveDeviceId = _attachedDevices.FirstOrDefault() ?? string.Empty;
                                    ActiveDeviceModel = string.Empty;
                                }
                            }
                        }
                        else if (isEncoderError || runSeconds < 4.0)
                        {
                            // Encoder crash -> Downgrade encoder for this device
                            Log($"Scrcpy encoder/startup failure ({runSeconds:F1}s). Downgrading to software encoder fallback.");
                            ScrcpyProfile.MarkHardwareEncoderFailed(ActiveDeviceId);
                        }

                        // Check if device is still attached
                        if (!string.IsNullOrEmpty(ActiveDeviceId) && IsDeviceOnline(ActiveDeviceId))
                        {
                            // Fast capped retry backoff: 300ms, 800ms, 1500ms, max 3000ms
                            int delayMs = reconnectAttempt switch
                            {
                                1 => 300,
                                2 => 800,
                                3 => 1500,
                                _ => 3000
                            };

                            ChangeState(ConnectionState.Reconnecting, $"Retrying in {delayMs}ms...", reconnectAttempt);
                            WaitHandle.WaitAny(new[] { _reconnectSignal, _deviceChangedSignal, token.WaitHandle }, delayMs);
                        }
                        else
                        {
                            ChangeState(ConnectionState.ConnectionLost, "Device unplugged.");
                            reconnectAttempt = 0;
                            await Task.Delay(500, token);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    ChangeState(ConnectionState.AdbUnavailable, $"ADB Error: {ex.Message}");
                    WaitHandle.WaitAny(new[] { _reconnectSignal, token.WaitHandle }, 2000);
                }
            }

            KillScrcpy();
            StopTrackDevices();
        }

        private async Task MonitorActiveSessionAsync(string currentDevice, CancellationToken token)
        {
            if (_scrcpyProc == null || _scrcpyProc.HasExited) return;

            var tcs = new TaskCompletionSource<bool>();
            EventHandler onExited = (s, e) => tcs.TrySetResult(true);
            _scrcpyProc.Exited += onExited;

            if (_scrcpyProc.HasExited) return;

            lock (_deviceLock)
            {
                _attachedDevices.Add(currentDevice);
            }

            Log($"Active session monitoring started for device '{currentDevice}' (scrcpy PID: {_scrcpyProc.Id})");

            using (token.Register(() => tcs.TrySetCanceled()))
            {
                while (!tcs.Task.IsCompleted && !token.IsCancellationRequested)
                {
                    // Check every 500ms for faster disconnect responsiveness
                    var delayTask = Task.Delay(500, token);
                    var completedTask = await Task.WhenAny(tcs.Task, delayTask);

                    if (completedTask == tcs.Task)
                    {
                        Log($"Scrcpy process exited (ExitCode: {_scrcpyProc?.ExitCode})");
                        break;
                    }

                    // Check if track-devices reported device removed
                    if (!IsDeviceOnline(currentDevice))
                    {
                        Log($"Device '{currentDevice}' is no longer reported online by track-devices.");
                        KillScrcpy();
                        break;
                    }

                    if (_scrcpyProc == null || _scrcpyProc.HasExited)
                    {
                        Log("Scrcpy process is no longer running.");
                        break;
                    }
                }
            }

            try { if (_scrcpyProc != null) _scrcpyProc.Exited -= onExited; } catch { }
            KillScrcpy();
        }

        #endregion

        #region Scrcpy Supervisor

        private struct LaunchResult
        {
            public bool Success;
            public string ErrorMessage;
        }

        private async Task<LaunchResult> LaunchScrcpyAsync(string deviceId, string deviceModel, CancellationToken token)
        {
            KillScrcpy();

            string scrcpyExe = FindScrcpyExe();
            if (string.IsNullOrEmpty(scrcpyExe))
            {
                return new LaunchResult { Success = false, ErrorMessage = "scrcpy.exe not found" };
            }

            string screenTitle = $"Android_Screen_{deviceId}_{Environment.TickCount}";
            string args = ScrcpyProfile.BuildArguments(deviceId, screenTitle, deviceModel);

            Log($"LaunchScrcpyAsync starting: {scrcpyExe} {args}");

            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = scrcpyExe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(scrcpyExe) ?? string.Empty
            };

            psi.EnvironmentVariables["ADB"] = AndroidToolchain.AdbPath;

            StringBuilder stderrLog = new StringBuilder();
            StringBuilder stdoutLog = new StringBuilder();
            bool textureReady = false;

            void ProcessScrcpyLine(string line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                try
                {
                    // Detect scrcpy texture resolution: "INFO: Texture: 720x1280" or "INFO: New texture: 1080x2400"
                    var match = System.Text.RegularExpressions.Regex.Match(
                        line,
                        @"(?:Texture|texture|size)\s*:\s*(\d+)x(\d+)",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    if (match.Success &&
                        int.TryParse(match.Groups[1].Value, out int tw) &&
                        int.TryParse(match.Groups[2].Value, out int th))
                    {
                        textureReady = true;
                        if (tw > 0 && th > 0 && (tw != DeviceScreenWidth || th != DeviceScreenHeight))
                        {
                            DeviceScreenWidth = tw;
                            DeviceScreenHeight = th;
                            Log($"Scrcpy stream texture updated: {tw}x{th} (Ratio: {DeviceAspectRatio:F4})");
                            DeviceResolutionChanged?.Invoke(this, (tw, th));
                        }
                    }
                }
                catch { }
            }

            lock (_scrcpyLock)
            {
                _scrcpyProc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                _scrcpyProc.OutputDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        stdoutLog.AppendLine(e.Data);
                        ProcessScrcpyLine(e.Data);
                    }
                };
                _scrcpyProc.ErrorDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        stderrLog.AppendLine(e.Data);
                        ProcessScrcpyLine(e.Data);
                    }
                };

                _scrcpyProc.Start();
                _scrcpyProc.BeginOutputReadLine();
                _scrcpyProc.BeginErrorReadLine();
                Log($"scrcpy process started with PID: {_scrcpyProc.Id}");
            }

            // Wait for BOTH the SDL2 window handle AND first texture frame (prevents D3D11 swapchain crash on early SetParent)
            IntPtr hwnd = IntPtr.Zero;
            int hwndFoundTick = -1;
            for (int i = 0; i < 120; i++)
            {
                if (token.IsCancellationRequested) return new LaunchResult { Success = false, ErrorMessage = "Cancelled" };

                if (_scrcpyProc == null || _scrcpyProc.HasExited)
                {
                    string err = (stderrLog.ToString() + "\n" + stdoutLog.ToString()).Trim();
                    Log($"scrcpy exited early! ExitCode={_scrcpyProc?.ExitCode}, Error={err}");
                    if (err.Contains("MediaCodec$CodecException") || err.Contains("Encoder exception") || err.Contains("IllegalArgumentException"))
                    {
                        ScrcpyProfile.MarkHardwareEncoderFailed(deviceId);
                    }
                    return new LaunchResult { Success = false, ErrorMessage = err };
                }

                if (hwnd == IntPtr.Zero)
                {
                    hwnd = FindWindow("SDL_app", screenTitle);
                    if (hwnd != IntPtr.Zero)
                    {
                        _scrcpyHwnd = hwnd;
                        hwndFoundTick = Environment.TickCount;
                        Log($"Found SDL2 screen HWND: {hwnd} on attempt {i + 1}");
                    }
                }

                // Ready to embed once HWND exists AND either texture is rendered or 350ms grace elapsed
                if (hwnd != IntPtr.Zero && (textureReady || (Environment.TickCount - hwndFoundTick) >= 350))
                {
                    break;
                }

                int pollDelay = (i < 30) ? 20 : 40;
                await Task.Delay(pollDelay, token);
            }

            if (hwnd == IntPtr.Zero)
            {
                Log("SDL2 screen HWND timeout!");
                return new LaunchResult { Success = false, ErrorMessage = "Window handle timeout" };
            }

            // Invoke embedding action on UI Thread
            bool embedOk = false;
            if (EmbedScrcpyAction != null)
            {
                embedOk = EmbedScrcpyAction(hwnd);
                Log($"EmbedScrcpyAction returned: {embedOk}");
            }

            if (!embedOk)
            {
                return new LaunchResult { Success = false, ErrorMessage = "Embed failed" };
            }

            // Verify scrcpy stays alive right after Win32 SetParent/MoveWindow (SC-12.10 Real Verification)
            await Task.Delay(150, token);
            if (_scrcpyProc == null || _scrcpyProc.HasExited)
            {
                string err = (stderrLog.ToString() + "\n" + stdoutLog.ToString()).Trim();
                Log($"scrcpy exited right after embed! ExitCode={_scrcpyProc?.ExitCode}, Output={err}");
                return new LaunchResult { Success = false, ErrorMessage = string.IsNullOrEmpty(err) ? "scrcpy exited after embed" : err };
            }

            return new LaunchResult { Success = true };
        }

        public void KillScrcpy()
        {
            Process? procToKill;
            lock (_scrcpyLock)
            {
                procToKill = _scrcpyProc;
                _scrcpyProc = null;
                _scrcpyHwnd = IntPtr.Zero;
            }

            if (procToKill == null) return;

            try
            {
                if (!procToKill.HasExited)
                {
                    procToKill.Kill();
                }
            }
            catch { }
            finally
            {
                try { procToKill.Dispose(); } catch { }
            }
        }

        private string FindScrcpyExe() => AndroidToolchain.ScrcpyPath;

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        #endregion

        #region Event-driven TrackDevices Listener

        private void StartTrackDevices(CancellationToken token)
        {
            // Seed current devices immediately so initial connection is instant
            Task.Run(async () =>
            {
                try
                {
                    var initialDevices = await DeviceTelemetryService.GetAllConnectedDevicesAsync();
                    if (initialDevices.Count > 0)
                    {
                        lock (_deviceLock)
                        {
                            foreach (var d in initialDevices) _attachedDevices.Add(d);
                        }
                        _deviceChangedSignal.Set();
                    }
                }
                catch { }
            }, token);

            Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        string adb = GetAdbPath();
                        Log($"Starting adb track-devices with {adb}");
                        var psi = new ProcessStartInfo
                        {
                            FileName = adb,
                            Arguments = "track-devices",
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = false, // Prevents Windows pipe buffer deadlock
                            CreateNoWindow = true,
                            StandardOutputEncoding = Encoding.UTF8
                        };

                        _trackProc = new Process { StartInfo = psi };
                        _trackProc.Start();

                        // adb track-devices uses a 4-byte ASCII hex length-prefixed framing protocol:
                        //   <4-hex-len><payload>
                        // e.g. "001094dbfe7f\tdevice\n" or "0000" when all devices disconnect.
                        var baseStream = _trackProc.StandardOutput.BaseStream;
                        await ReadTrackDevicesStreamAsync(baseStream, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Log($"TrackDevices exception: {ex.Message}");
                    }

                    // Stream ended or crashed — fallback reconnect in 1.0s
                    await Task.Delay(1000, token);
                }
            }, token);
        }

        private async Task ReadTrackDevicesStreamAsync(Stream stream, CancellationToken token)
        {
            byte[] headerBuf = new byte[4];

            while (!token.IsCancellationRequested)
            {
                // Read first byte; skip any ADB daemon startup lines ("* daemon not running...")
                int firstByte = await ReadSingleByteAsync(stream, token);
                if (firstByte < 0) break;

                if (firstByte == '*' || firstByte == '\r' || firstByte == '\n')
                {
                    if (firstByte == '*')
                    {
                        // Drain until end of daemon banner line
                        int b;
                        while ((b = await ReadSingleByteAsync(stream, token)) >= 0 && b != '\n') { }
                    }
                    continue;
                }

                headerBuf[0] = (byte)firstByte;
                if (!await ReadExactBytesAsync(stream, headerBuf, 1, 3, token)) break;

                string lenHex = Encoding.ASCII.GetString(headerBuf);
                if (!int.TryParse(lenHex, System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out int payloadLen) ||
                    payloadLen < 0 || payloadLen > 65536)
                {
                    Log($"TrackDevices: unexpected frame header '{lenHex}', draining line.");
                    int b;
                    while ((b = await ReadSingleByteAsync(stream, token)) >= 0 && b != '\n') { }
                    continue;
                }

                string payload = string.Empty;
                if (payloadLen > 0)
                {
                    byte[] payloadBuf = new byte[payloadLen];
                    if (!await ReadExactBytesAsync(stream, payloadBuf, 0, payloadLen, token)) break;
                    payload = Encoding.UTF8.GetString(payloadBuf);
                }

                ApplyTrackDevicesSnapshot(payload);
            }
        }

        private static async Task<int> ReadSingleByteAsync(Stream stream, CancellationToken token)
        {
            byte[] single = new byte[1];
            int read = await stream.ReadAsync(single.AsMemory(0, 1), token);
            return read == 0 ? -1 : single[0];
        }

        private static async Task<bool> ReadExactBytesAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken token)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(offset + totalRead, count - totalRead), token);
                if (read == 0) return false;
                totalRead += read;
            }
            return true;
        }

        private void ApplyTrackDevicesSnapshot(string payload)
        {
            var onlineSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(payload))
            {
                var lines = payload.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var rawLine in lines)
                {
                    string clean = rawLine.Trim();
                    if (string.IsNullOrEmpty(clean) ||
                        clean.StartsWith("*", StringComparison.OrdinalIgnoreCase) ||
                        clean.StartsWith("List of", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var parts = clean.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        string serial = parts[0].Trim();
                        string state = parts[1].Trim();
                        if (state.Equals("device", StringComparison.OrdinalIgnoreCase))
                        {
                            onlineSet.Add(serial);
                        }
                    }
                }
            }

            bool changed;
            lock (_deviceLock)
            {
                changed = !_attachedDevices.SetEquals(onlineSet);
                _attachedDevices.Clear();
                foreach (var s in onlineSet)
                {
                    _attachedDevices.Add(s);
                }
                Log($"TrackDevices snapshot: online=[{string.Join(", ", _attachedDevices)}] (changed={changed})");
            }

            _deviceChangedSignal.Set();
            if (changed)
            {
                AttachedDevicesChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void StopTrackDevices()
        {
            try
            {
                if (_trackProc != null && !_trackProc.HasExited)
                {
                    _trackProc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally
            {
                _trackProc?.Dispose();
                _trackProc = null;
            }
        }

        /// <summary>
        /// Gets the preferred online device. If the currently active device is still attached,
        /// keeps it to prevent random device switching when multiple phones are connected.
        /// </summary>
        private string GetFirstOnlineDevice()
        {
            lock (_deviceLock)
            {
                if (!string.IsNullOrEmpty(ActiveDeviceId) && _attachedDevices.Contains(ActiveDeviceId))
                {
                    return ActiveDeviceId;
                }
                return _attachedDevices.FirstOrDefault() ?? string.Empty;
            }
        }

        private bool IsDeviceOnline(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return false;
            lock (_deviceLock)
            {
                return _attachedDevices.Contains(serial);
            }
        }

        private string GetAdbPath() => AndroidToolchain.AdbPath;

        #endregion

        public void Dispose()
        {
            Stop();
            _reconnectSignal.Dispose();
            _deviceChangedSignal.Dispose();
        }
    }
}
