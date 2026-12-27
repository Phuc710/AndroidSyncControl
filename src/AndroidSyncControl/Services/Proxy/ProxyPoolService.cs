using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure;
using AndroidSyncControl.Services.Device;

namespace AndroidSyncControl.Services.Proxy
{
    public class ProxyPoolService : IDisposable
    {
        private static readonly Lazy<ProxyPoolService> _instance = new(() => new ProxyPoolService());
        public static ProxyPoolService Instance => _instance.Value;
        public static bool IsInitialized => _instance.IsValueCreated;

        public static void ShutdownIfInitialized()
        {
            if (_instance.IsValueCreated)
            {
                _instance.Value.Dispose();
            }
        }

        private readonly string _storagePath;
        private readonly Timer _healthCheckTimer;
        private bool _isCheckingAll = false;
        private bool _autoFailoverEnabled = true;

        public ObservableCollection<ProxyItem> Proxies { get; } = new();
        public ProxyGatewayService GatewayService { get; } = new();

        public event Action<string>? OnLog;

        public bool AutoFailoverEnabled
        {
            get => _autoFailoverEnabled;
            set => _autoFailoverEnabled = value;
        }

        public ProxyPoolService()
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            _storagePath = AppPaths.ProxiesConfigFile;

            // One-time migration from legacy Roaming %APPDATA%\AndroidSyncControl\proxies.json if present
            if (!File.Exists(_storagePath))
            {
                string legacyPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    AppPaths.AppName,
                    "proxies.json");
                if (File.Exists(legacyPath))
                {
                    try { File.Copy(legacyPath, _storagePath, overwrite: false); } catch { }
                }
            }

            int basePort = 9000;
            int checkMinutes = 5;
            try
            {
                var setting = Singleton.Setting.Setting;
                if (setting != null)
                {
                    if (setting.GatewayBasePort > 1024) basePort = setting.GatewayBasePort;
                    if (setting.ProxyCheckIntervalMinutes > 0) checkMinutes = setting.ProxyCheckIntervalMinutes;
                }
            }
            catch { }

            GatewayService.BasePort = basePort;
            LoadProxies();

            _healthCheckTimer = new Timer(
                async _ => await RunPeriodicHealthCheckAsync(),
                null,
                TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(checkMinutes));

            GatewayService.OnLog += msg => Log(msg);
        }

        private void Log(string msg) => OnLog?.Invoke(msg);

        public void AddProxy(ProxyItem item)
        {
            if (item == null) return;
            // Prevent duplicate host:port
            var existing = Proxies.FirstOrDefault(p => p.Host == item.Host && p.Port == item.Port);
            if (existing != null)
            {
                existing.Username = item.Username;
                existing.Password = item.Password;
                existing.Type = item.Type;
            }
            else
            {
                Proxies.Add(item);
            }
            SaveProxies();
        }

        public void AddRange(IEnumerable<ProxyItem> items)
        {
            foreach (var item in items)
            {
                var existing = Proxies.FirstOrDefault(p => p.Host == item.Host && p.Port == item.Port);
                if (existing != null)
                {
                    existing.Username = item.Username;
                    existing.Password = item.Password;
                    existing.Type = item.Type;
                }
                else
                {
                    Proxies.Add(item);
                }
            }
            SaveProxies();
        }

        public void RemoveProxy(ProxyItem item)
        {
            if (item == null) return;
            if (!string.IsNullOrEmpty(item.AssignedDeviceSerial))
            {
                UnassignProxyFromDevice(item.AssignedDeviceSerial);
            }
            Proxies.Remove(item);
            SaveProxies();
        }

        public void RemoveSelected()
        {
            var selected = Proxies.Where(p => p.IsSelected).ToList();
            foreach (var item in selected)
            {
                RemoveProxy(item);
            }
        }

        public async Task<bool> TestProxyAsync(ProxyItem proxy, int timeoutMs = 7000)
        {
            if (proxy == null) return false;
            proxy.Status = ProxyStatus.Checking;

            var sw = Stopwatch.StartNew();
            try
            {
                var webProxy = new WebProxy(proxy.Host, proxy.Port);
                if (!string.IsNullOrEmpty(proxy.Username))
                {
                    webProxy.Credentials = new NetworkCredential(proxy.Username, proxy.Password ?? "");
                }

                using var handler = new SocketsHttpHandler
                {
                    Proxy = webProxy,
                    UseProxy = true,
                    ConnectTimeout = TimeSpan.FromMilliseconds(timeoutMs)
                };

                using var client = new HttpClient(handler)
                {
                    Timeout = TimeSpan.FromMilliseconds(timeoutMs)
                };

                // Fast IP check endpoints
                string[] checkUrls = { "http://api.ipify.org", "http://icanhazip.com", "http://ipinfo.io/ip" };
                string? detectedIp = null;

                foreach (var url in checkUrls)
                {
                    try
                    {
                        var resp = await client.GetStringAsync(url);
                        var ip = resp.Trim();
                        if (IPAddress.TryParse(ip, out _))
                        {
                            detectedIp = ip;
                            break;
                        }
                    }
                    catch { }
                }

                sw.Stop();

                if (!string.IsNullOrEmpty(detectedIp))
                {
                    proxy.Status = ProxyStatus.Live;
                    proxy.LatencyMs = (int)sw.ElapsedMilliseconds;
                    proxy.OutgoingIp = detectedIp;
                    proxy.LastChecked = DateTimeOffset.Now;
                    Log($"[Proxy-Live] {proxy.FullAddress} -> Outgoing: {detectedIp} ({proxy.LatencyMs}ms)");
                    return true;
                }
            }
            catch (Exception ex)
            {
                Log($"[Proxy-Dead] {proxy.FullAddress} check failed: {ex.Message}");
            }

            sw.Stop();
            proxy.Status = ProxyStatus.Dead;
            proxy.LatencyMs = -1;
            proxy.LastChecked = DateTimeOffset.Now;

            // Trigger auto-failover if this proxy was bound to an active device!
            if (_autoFailoverEnabled && !string.IsNullOrEmpty(proxy.AssignedDeviceSerial))
            {
                _ = HandleProxyFailoverAsync(proxy);
            }

            return false;
        }

        public async Task TestAllProxiesAsync()
        {
            if (_isCheckingAll) return;
            _isCheckingAll = true;

            try
            {
                Log($"Testing health of {Proxies.Count} proxies in parallel...");
                using var semaphore = new SemaphoreSlim(10); // 10 concurrent tests
                var tasks = Proxies.Select(async p =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        await TestProxyAsync(p);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }).ToList();

                await Task.WhenAll(tasks);
                SaveProxies();
                Log("All proxies test completed.");
            }
            finally
            {
                _isCheckingAll = false;
            }
        }

        public async Task<bool> AssignProxyToDeviceAsync(string serial, ProxyItem proxy)
        {
            if (string.IsNullOrEmpty(serial) || proxy == null) return false;

            // Clear previous assignment for this device if any
            var prev = Proxies.FirstOrDefault(p => p.AssignedDeviceSerial == serial);
            if (prev != null && prev != proxy)
            {
                prev.AssignedDeviceSerial = null;
                prev.LocalGatewayPort = 0;
            }

            proxy.AssignedDeviceSerial = serial;

            // Start or update local gateway
            var gw = GatewayService.StartOrUpdateGateway(serial, proxy);
            proxy.LocalGatewayPort = gw.LocalPort;

            // Configure device HTTP proxy via ADB!
            // Direct phone to PC host IP or 127.0.0.1 via reverse forward
            try
            {
                // Setup ADB reverse forward: phone localhost:PORT -> PC localhost:PORT
                await Adb.AdbExecutor.RunAdbAsync(serial, $"reverse tcp:{gw.LocalPort} tcp:{gw.LocalPort}");
                await DeviceNetworkService.SetProxyAsync(serial, $"127.0.0.1:{gw.LocalPort}");
                Log($"Assigned proxy {proxy.FullAddress} to device {serial} via Gateway 127.0.0.1:{gw.LocalPort}");
                SaveProxies();
                return true;
            }
            catch (Exception ex)
            {
                Log($"Failed to configure proxy on device {serial}: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> AutoAssignBestProxyToDeviceAsync(string serial)
        {
            // Find live proxy with lowest latency that isn't assigned yet
            var candidate = Proxies
                .Where(p => p.Status == ProxyStatus.Live && string.IsNullOrEmpty(p.AssignedDeviceSerial))
                .OrderBy(p => p.LatencyMs)
                .FirstOrDefault();

            if (candidate == null)
            {
                // If all assigned, pick lowest latency live proxy
                candidate = Proxies
                    .Where(p => p.Status == ProxyStatus.Live)
                    .OrderBy(p => p.LatencyMs)
                    .FirstOrDefault();
            }

            if (candidate != null)
            {
                return await AssignProxyToDeviceAsync(serial, candidate);
            }

            Log($"No available live proxy found for device {serial}");
            return false;
        }

        public void UnassignProxyFromDevice(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return;
            var proxy = Proxies.FirstOrDefault(p => p.AssignedDeviceSerial == serial);
            if (proxy != null)
            {
                proxy.AssignedDeviceSerial = null;
                proxy.LocalGatewayPort = 0;
            }

            GatewayService.StopGateway(serial);

            _ = Task.Run(async () =>
            {
                try
                {
                    await DeviceNetworkService.SetProxyAsync(serial, string.Empty);
                    await Adb.AdbExecutor.RunAdbAsync(serial, "reverse --remove-all");
                    Log($"Removed proxy settings from device {serial}");
                }
                catch { }
            });

            SaveProxies();
        }

        private async Task HandleProxyFailoverAsync(ProxyItem deadProxy)
        {
            string? serial = deadProxy.AssignedDeviceSerial;
            if (string.IsNullOrEmpty(serial)) return;

            Log($"[FAILOVER] Proxy {deadProxy.FullAddress} died on device {serial}. Searching backup...");

            // Find a healthy substitute
            var substitute = Proxies
                .Where(p => p != deadProxy && p.Status == ProxyStatus.Live && string.IsNullOrEmpty(p.AssignedDeviceSerial))
                .OrderBy(p => p.LatencyMs)
                .FirstOrDefault();

            if (substitute != null)
            {
                Log($"[FAILOVER] Switching device {serial} to backup proxy {substitute.FullAddress} ({substitute.LatencyMs}ms)");
                await AssignProxyToDeviceAsync(serial, substitute);
            }
            else
            {
                Log($"[FAILOVER] No healthy backup proxy available for device {serial}!");
            }
        }

        private async Task RunPeriodicHealthCheckAsync()
        {
            if (Proxies.Count == 0) return;
            await TestAllProxiesAsync();
        }

        public void LoadProxies()
        {
            try
            {
                if (File.Exists(_storagePath))
                {
                    string json = File.ReadAllText(_storagePath);
                    var items = JsonSerializer.Deserialize<List<ProxyItem>>(json);
                    if (items != null)
                    {
                        Proxies.Clear();
                        foreach (var it in items)
                        {
                            // Reset temporary runtime state
                            it.Status = ProxyStatus.Unknown;
                            it.LocalGatewayPort = 0;
                            Proxies.Add(it);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Failed to load proxies: {ex.Message}");
            }
        }

        public void SaveProxies()
        {
            try
            {
                string json = JsonSerializer.Serialize(Proxies.ToList(), new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_storagePath, json);
            }
            catch (Exception ex)
            {
                Log($"Failed to save proxies: {ex.Message}");
            }
        }

        public void Dispose()
        {
            _healthCheckTimer.Dispose();
            GatewayService.Dispose();
            SaveProxies();
        }
    }
}
