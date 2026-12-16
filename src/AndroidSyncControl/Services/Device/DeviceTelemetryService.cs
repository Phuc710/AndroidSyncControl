using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AndroidSyncControl.Services.Adb;

namespace AndroidSyncControl.Services.Device
{
    /// <summary>
    /// Full snapshot of a device's identity, hardware, battery and network state.
    /// All fields queried dynamically at runtime — KR-06: Zero Hardcoding.
    /// </summary>
    public sealed class DeviceSnapshot
    {
        public string Serial        { get; init; } = string.Empty;
        public string Brand         { get; init; } = string.Empty;
        public string Model         { get; init; } = string.Empty;
        public string AndroidVersion{ get; init; } = string.Empty;
        public int    ApiLevel      { get; init; } = 0;
        public string SocChip       { get; init; } = string.Empty;
        public string SerialHw      { get; init; } = string.Empty;
        public string AndroidId     { get; init; } = string.Empty;
        public string BatteryLevel  { get; init; } = "N/A";
        // Network
        public string PublicIp      { get; init; } = string.Empty;
        public string ActiveIface   { get; init; } = string.Empty;
        public string WlanIp        { get; init; } = string.Empty;
        public string MobileIp      { get; init; } = string.Empty;
        public string VpnIp         { get; init; } = string.Empty;
        // Derived helpers: prefer real Public IP (what Shopee actually sees) over local/CGNAT IP
        public string BestIp        => !string.IsNullOrEmpty(PublicIp) ? PublicIp
                                     : !string.IsNullOrEmpty(VpnIp)    ? VpnIp
                                     : !string.IsNullOrEmpty(MobileIp) ? MobileIp
                                     : !string.IsNullOrEmpty(WlanIp)   ? WlanIp
                                     : "---";
        public string NetworkType   => ResolveNetworkType();

        private string ResolveNetworkType()
        {
            if (!string.IsNullOrEmpty(ActiveIface))
            {
                if (Regex.IsMatch(ActiveIface, @"^(tun|ppp|wg)", RegexOptions.IgnoreCase)) return "VPN";
                if (Regex.IsMatch(ActiveIface, @"^wlan", RegexOptions.IgnoreCase)) return "WiFi";
                if (Regex.IsMatch(ActiveIface, @"rmnet|ccmni|pdp_ip|seth|wwan|data\d|clat", RegexOptions.IgnoreCase)) return "4G Cellular";
            }
            if (!string.IsNullOrEmpty(VpnIp)) return "VPN";
            if (!string.IsNullOrEmpty(MobileIp)) return "4G Cellular";
            if (!string.IsNullOrEmpty(WlanIp)) return "WiFi";
            return "Unknown";
        }
        public string DisplayModel  => string.IsNullOrEmpty(Brand) ? Model
                                     : $"{Brand.ToUpperInvariant()} {Model}";
    }

    /// <summary>
    /// Service for reading Android device telemetry, identity, resolution and network state.
    /// KR-06: Zero Hardcoding — all properties queried dynamically at runtime.
    /// </summary>
    public static class DeviceTelemetryService
    {
        // ── Active / All Device Discovery ────────────────────────────────────

        public static async Task<string> GetActiveDeviceAsync()
        {
            var entries = await GetAllDeviceEntriesAsync();
            foreach (var e in entries)
                if (e.State.Equals("device", StringComparison.OrdinalIgnoreCase))
                    return e.Serial;
            return string.Empty;
        }

        /// <summary>ADB device entry with connection state (device | unauthorized | offline | recovery).</summary>
        public sealed record AdbDeviceEntry(string Serial, string State);

        private static readonly HashSet<string> ValidAdbStates = new(StringComparer.OrdinalIgnoreCase)
        {
            "device", "unauthorized", "offline", "recovery", "sideload", "bootloader"
        };

        /// <summary>Returns ALL detected ADB devices with their actual connection state (including unauthorized).</summary>
        public static async Task<List<AdbDeviceEntry>> GetAllDeviceEntriesAsync()
        {
            var result = new List<AdbDeviceEntry>();
            try
            {
                string raw = await AdbExecutor.RunAdbAsync(string.Empty, "devices", 3000);
                foreach (var line in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = line.Trim();
                    if (string.IsNullOrEmpty(trimmed) ||
                        trimmed.StartsWith("*") ||
                        trimmed.StartsWith("List of", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("adb", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Strict ADB devices format: "<serial>\t<state>" (only 2 columns, known ADB state)
                    var parts = trimmed.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && ValidAdbStates.Contains(parts[1]))
                    {
                        result.Add(new AdbDeviceEntry(parts[0], parts[1]));
                    }
                }
            }
            catch { }
            return result;
        }

        /// <summary>Returns ALL currently online ADB device serials.</summary>
        public static async Task<List<string>> GetAllConnectedDevicesAsync()
        {
            var result = new List<string>();
            foreach (var e in await GetAllDeviceEntriesAsync())
                if (e.State.Equals("device", StringComparison.OrdinalIgnoreCase))
                    result.Add(e.Serial);
            return result;
        }

        // ── Individual property queries (kept for backward compat) ────────────

        public static async Task<string> GetDeviceModelAsync(string deviceId)
        {
            try
            {
                string m = (await AdbExecutor.RunAdbAsync(deviceId, "shell getprop ro.product.model", 3000)).Trim();
                if (!string.IsNullOrEmpty(m)) return m;
            }
            catch { }
            return "Android Device";
        }

        public static async Task<string> GetAndroidVersionAsync(string deviceId)
        {
            try
            {
                string v = (await AdbExecutor.RunAdbAsync(deviceId, "shell getprop ro.build.version.release", 3000)).Trim();
                if (!string.IsNullOrEmpty(v)) return $"Android {v}";
            }
            catch { }
            return "Android";
        }

        public static async Task<(int width, int height)> GetDeviceResolutionAsync(string deviceId)
        {
            try
            {
                string outStr = await AdbExecutor.RunAdbAsync(deviceId, "shell wm size", 3000);
                int baseW = 720, baseH = 1280;
                foreach (var line in outStr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var match = Regex.Match(line, @"(\d+)\s*x\s*(\d+)");
                    if (match.Success
                        && int.TryParse(match.Groups[1].Value, out int w)
                        && int.TryParse(match.Groups[2].Value, out int h)
                        && w > 0 && h > 0)
                    {
                        baseW = w; baseH = h; break;
                    }
                }
                try
                {
                    string rotOut = await AdbExecutor.RunAdbAsync(deviceId, "shell dumpsys window", 3000);
                    var rotMatch = Regex.Match(rotOut, @"mCurrentRotation=ROTATION_(\d+)");
                    if (rotMatch.Success && int.TryParse(rotMatch.Groups[1].Value, out int rot) && (rot == 1 || rot == 3))
                    {
                        int tmp = baseW; baseW = baseH; baseH = tmp;
                    }
                }
                catch { }
                return (baseW, baseH);
            }
            catch { }
            return (720, 1280);
        }

        // ── Full parallel snapshot (the MAIN method) ──────────────────────────

        /// <summary>
        /// Queries ALL device properties in parallel using Task.WhenAll.
        /// Single call replaces 9 sequential adb round-trips.
        /// Returns a strongly-typed <see cref="DeviceSnapshot"/> — SC-12.2: Real Data Only.
        /// </summary>
        public static async Task<DeviceSnapshot> GetDeviceSnapshotAsync(string deviceId)
        {
            // Fan-out: all queries run simultaneously (including real Public IP & active egress route)
            var t_androidId = AdbExecutor.RunAdbAsync(deviceId, "shell settings get secure android_id", 3000);
            var t_model     = AdbExecutor.RunAdbAsync(deviceId, "shell getprop ro.product.model",        3000);
            var t_brand     = AdbExecutor.RunAdbAsync(deviceId, "shell getprop ro.product.brand",        3000);
            var t_ver       = AdbExecutor.RunAdbAsync(deviceId, "shell getprop ro.build.version.release",3000);
            var t_sdk       = AdbExecutor.RunAdbAsync(deviceId, "shell getprop ro.build.version.sdk",    3000);
            var t_soc       = AdbExecutor.RunAdbAsync(deviceId, "shell getprop ro.board.platform",       3000);
            var t_serial    = AdbExecutor.RunAdbAsync(deviceId, "shell getprop ro.serialno",             3000);
            var t_battery   = AdbExecutor.RunAdbAsync(deviceId, "shell dumpsys battery 2>/dev/null",     4000);
            var t_ip        = AdbExecutor.RunAdbAsync(deviceId, "shell ip -f inet addr 2>/dev/null",     3000);
            var t_route     = AdbExecutor.RunAdbAsync(deviceId, "shell ip route get 8.8.8.8 2>/dev/null", 3000);
            var t_pubIp     = AdbExecutor.RunAdbAsync(deviceId, "shell curl -s --max-time 3 https://api.ipify.org 2>/dev/null", 4000);

            await Task.WhenAll(t_androidId, t_model, t_brand, t_ver, t_sdk, t_soc, t_serial, t_battery, t_ip, t_route, t_pubIp);

            string androidId = t_androidId.Result.Trim();
            string model     = t_model.Result.Trim();
            string brand     = t_brand.Result.Trim();
            string ver       = t_ver.Result.Trim();
            string soc       = t_soc.Result.Trim();
            string serialHw  = t_serial.Result.Trim();
            string batteryRaw= t_battery.Result;
            string ipRaw     = t_ip.Result;
            string routeRaw  = t_route.Result;
            string pubIpRaw  = t_pubIp.Result.Trim();

            string publicIp = Regex.IsMatch(pubIpRaw, @"^\d{1,3}(\.\d{1,3}){3}$") ? pubIpRaw : string.Empty;
            string activeIface = string.Empty;
            var routeMatch = Regex.Match(routeRaw, @"\bdev\s+(\S+)");
            if (routeMatch.Success) activeIface = routeMatch.Groups[1].Value.Trim();

            int.TryParse(t_sdk.Result.Trim(), out int apiLevel);

            // Parse battery level
            string batteryLevel = "N/A";
            var bMatch = Regex.Match(batteryRaw, @"level:\s*(\d+)");
            if (bMatch.Success) batteryLevel = $"{bMatch.Groups[1].Value}%";

            // Parse IP addresses per interface type
            string wlanIp = string.Empty, mobileIp = string.Empty, vpnIp = string.Empty;
            string currentIface = string.Empty;

            foreach (var line in ipRaw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;

                if (char.IsDigit(trimmed[0]) && trimmed.Contains(": "))
                {
                    var iparts = trimmed.Split(new[] { ": " }, StringSplitOptions.None);
                    if (iparts.Length > 1) currentIface = iparts[1].Split(':')[0].Trim();
                }
                else if (trimmed.StartsWith("inet ") && !trimmed.Contains("127.0.0.1"))
                {
                    var aparts = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (aparts.Length > 1)
                    {
                        string addr = aparts[1].Split('/')[0];
                        if (Regex.IsMatch(currentIface, @"^(tun|ppp|wg)", RegexOptions.IgnoreCase))
                            vpnIp = $"{addr} ({currentIface})";
                        else if (Regex.IsMatch(currentIface, @"^wlan", RegexOptions.IgnoreCase))
                            wlanIp = addr;
                        else if (Regex.IsMatch(currentIface,
                                     @"rmnet|ccmni|pdp_ip|v4-rmnet|rmnet_data|seth|wwan|data\d|clat",
                                     RegexOptions.IgnoreCase))
                            mobileIp = addr;
                    }
                }
            }

            return new DeviceSnapshot
            {
                Serial         = deviceId,
                Brand          = brand,
                Model          = model,
                AndroidVersion = ver,
                ApiLevel       = apiLevel,
                SocChip        = soc,
                SerialHw       = serialHw,
                AndroidId      = androidId,
                BatteryLevel   = batteryLevel,
                PublicIp       = publicIp,
                ActiveIface    = activeIface,
                WlanIp         = wlanIp,
                MobileIp       = mobileIp,
                VpnIp          = vpnIp,
            };
        }

        /// <summary>
        /// Formats a <see cref="DeviceSnapshot"/> into a human-readable multi-line info string
        /// (shown in sidebar info card or MessageBox).
        /// </summary>
        public static string FormatSnapshotInfo(DeviceSnapshot snap)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Hãng & Model : {snap.Brand.ToUpperInvariant()} {snap.Model}");
            sb.AppendLine($"Android      : {snap.AndroidVersion} (API {snap.ApiLevel})");
            if (!string.IsNullOrEmpty(snap.SocChip))
                sb.AppendLine($"SoC / Chip   : {snap.SocChip}");
            sb.AppendLine($"Serial (HW)  : {snap.SerialHw}");
            sb.AppendLine($"Android ID   : {snap.AndroidId}");
            sb.AppendLine($"Pin          : {snap.BatteryLevel}");
            sb.AppendLine($"Mạng         : {snap.NetworkType}");
            if (!string.IsNullOrEmpty(snap.PublicIp))
                sb.AppendLine($"Public IP    : {snap.PublicIp}");
            if (!string.IsNullOrEmpty(snap.VpnIp))
                sb.AppendLine($"VPN          : {snap.VpnIp}");
            if (!string.IsNullOrEmpty(snap.MobileIp))
                sb.AppendLine($"4G IP        : {snap.MobileIp}");
            if (!string.IsNullOrEmpty(snap.WlanIp))
                sb.AppendLine($"WiFi IP      : {snap.WlanIp}");
            return sb.ToString().TrimEnd();
        }

        /// <summary>Legacy adapter — still used by ShopeeSidebar "Phone Info" button (MessageBox flow).</summary>
        public static async Task<string> GetPhoneInfoAsync(string deviceId)
        {
            var snap = await GetDeviceSnapshotAsync(deviceId);
            return FormatSnapshotInfo(snap);
        }
    }
}
