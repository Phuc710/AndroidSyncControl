using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure;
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

    public sealed class ConnectionStateChangedEventArgs : EventArgs
    {
        public ConnectionState State { get; init; }
        public string DeviceId { get; init; } = string.Empty;
        public string DeviceModel { get; init; } = string.Empty;
        public int Attempt { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>
    /// Event-driven ADB device tracking supervisor using <c>adb track-devices</c> length-prefixed framing.
    /// Zero polling loop overhead; logs exclusively to canonical <see cref="AppPaths.LogsDir"/>.
    /// Screen rendering itself is handled natively in-process by <see cref="DeviceControlWindow"/> (TqkLibrary.Scrcpy.Wpf).
    /// </summary>
    public sealed class DeviceConnectionSupervisor : IDisposable
    {
        private static readonly Lazy<DeviceConnectionSupervisor> _instance =
            new(() => new DeviceConnectionSupervisor());

        public static DeviceConnectionSupervisor Instance => _instance.Value;
        public static bool IsInitialized => _instance.IsValueCreated;

        public static void ShutdownIfInitialized()
        {
            if (_instance.IsValueCreated)
            {
                _instance.Value.Stop();
            }
        }

        public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;
        public event EventHandler? AttachedDevicesChanged;

        private ConnectionState _currentState = ConnectionState.Initializing;
        public ConnectionState CurrentState => _currentState;

        public string ActiveDeviceId { get; private set; } = string.Empty;
        public string ActiveDeviceModel { get; private set; } = string.Empty;

        private CancellationTokenSource? _cts;
        private Task? _supervisorTask;
        private readonly AutoResetEvent _reconnectSignal = new(false);

        private Process? _trackProc;
        private readonly HashSet<string> _attachedDevices = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _deviceLock = new();
        private readonly AutoResetEvent _deviceChangedSignal = new(false);
        private int _disposed;

        private DeviceConnectionSupervisor() { }

        public void Start()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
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
        }

        public void RequestReconnectNow() => _reconnectSignal.Set();

        public async Task<bool> ManualConnectAsync(string? preferredSerial = null)
        {
            Log($"ManualConnectAsync triggered (preferred='{preferredSerial}')");
            try
            {
                var onlineDevices = await DeviceTelemetryService.GetAllConnectedDevicesAsync();

                lock (_deviceLock)
                {
                    _attachedDevices.Clear();
                    foreach (var d in onlineDevices)
                    {
                        if (!string.IsNullOrWhiteSpace(d))
                            _attachedDevices.Add(d.Trim());
                    }

                    if (!string.IsNullOrEmpty(preferredSerial) && _attachedDevices.Contains(preferredSerial))
                    {
                        ActiveDeviceId = preferredSerial;
                    }
                    else if (string.IsNullOrEmpty(ActiveDeviceId) || !_attachedDevices.Contains(ActiveDeviceId))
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
            _reconnectSignal.Set();
        }

        private static void Log(string msg)
        {
            try
            {
                File.AppendAllText(
                    AppPaths.GetLogFilePath("scrcpy.log"),
                    $"[{DateTime.Now:HH:mm:ss.fff}] [Supervisor] {msg}\r\n");
            }
            catch { }
        }

        private void ChangeState(ConnectionState newState, string message = "", int attempt = 0)
        {
            if (_currentState == newState &&
                (newState == ConnectionState.Connected || newState == ConnectionState.DeviceDetected || newState == ConnectionState.Searching))
            {
                return;
            }

            Log($"State -> {newState} (Attempt={attempt}, Msg='{message}', Device='{ActiveDeviceId}')");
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

        private async Task SupervisorLoopAsync(CancellationToken token)
        {
            ChangeState(ConnectionState.Initializing, "Initializing ADB device tracker...");
            StartTrackDevices(token);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    string detectedDevice = GetFirstOnlineDevice();

                    if (string.IsNullOrEmpty(detectedDevice))
                    {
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
                        ChangeState(ConnectionState.Searching, "Searching for device...");
                    }
                    else
                    {
                        ActiveDeviceId = detectedDevice;
                        ChangeState(ConnectionState.DeviceDetected, $"Found {detectedDevice}");
                    }

                    WaitHandle.WaitAny(new[] { _deviceChangedSignal, _reconnectSignal, token.WaitHandle }, 1500);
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

            StopTrackDevices();
        }

        private void StartTrackDevices(CancellationToken token)
        {
            _ = Task.Run(async () =>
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

            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        string adb = AndroidToolchain.AdbPath;
                        Log($"Starting adb track-devices with {adb}");
                        var psi = new ProcessStartInfo
                        {
                            FileName = adb,
                            Arguments = "track-devices",
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = false,
                            CreateNoWindow = true,
                            StandardOutputEncoding = Encoding.UTF8
                        };

                        _trackProc = new Process { StartInfo = psi };
                        _trackProc.Start();

                        await ReadTrackDevicesStreamAsync(_trackProc.StandardOutput.BaseStream, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Log($"TrackDevices exception: {ex.Message}");
                    }

                    await Task.Delay(1000, token);
                }
            }, token);
        }

        private async Task ReadTrackDevicesStreamAsync(Stream stream, CancellationToken token)
        {
            byte[] headerBuf = new byte[4];

            while (!token.IsCancellationRequested)
            {
                int firstByte = await ReadSingleByteAsync(stream, token);
                if (firstByte < 0) break;

                if (firstByte == '*' || firstByte == '\r' || firstByte == '\n')
                {
                    if (firstByte == '*')
                    {
                        int b;
                        while ((b = await ReadSingleByteAsync(stream, token)) >= 0 && b != '\n') { }
                    }
                    continue;
                }

                headerBuf[0] = (byte)firstByte;
                if (!await ReadExactBytesAsync(stream, headerBuf, 1, 3, token)) break;

                string lenHex = Encoding.ASCII.GetString(headerBuf);
                if (!int.TryParse(lenHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int payloadLen) ||
                    payloadLen < 0 || payloadLen > 65536)
                {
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
                    if (parts.Length >= 2 && parts[1].Trim().Equals("device", StringComparison.OrdinalIgnoreCase))
                    {
                        onlineSet.Add(parts[0].Trim());
                    }
                }
            }

            bool changed;
            lock (_deviceLock)
            {
                changed = !_attachedDevices.SetEquals(onlineSet);
                _attachedDevices.Clear();
                foreach (var s in onlineSet) _attachedDevices.Add(s);
                if (changed)
                {
                    Log($"TrackDevices snapshot: online=[{string.Join(", ", _attachedDevices)}]");
                }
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

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Stop();
            _reconnectSignal.Dispose();
            _deviceChangedSignal.Dispose();
            _cts?.Dispose();
        }
    }
}
