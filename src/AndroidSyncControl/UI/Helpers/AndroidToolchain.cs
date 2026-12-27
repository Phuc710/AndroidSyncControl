using System;
using System.IO;
using AndroidSyncControl.Infrastructure;

namespace AndroidSyncControl.UI.Helpers
{
    public static class AndroidToolchain
    {
        private static string _cachedAdb = string.Empty;
        private static string _cachedScrcpy = string.Empty;
        private static readonly object _lock = new object();

        public static string AdbPath
        {
            get
            {
                lock (_lock)
                {
                    if (string.IsNullOrEmpty(_cachedAdb) || !File.Exists(_cachedAdb))
                    {
                        _cachedAdb = ResolveAdb();
                    }
                    return _cachedAdb;
                }
            }
        }

        public static string ScrcpyPath
        {
            get
            {
                lock (_lock)
                {
                    if (string.IsNullOrEmpty(_cachedScrcpy) || !File.Exists(_cachedScrcpy))
                    {
                        _cachedScrcpy = ResolveScrcpy();
                    }
                    return _cachedScrcpy;
                }
            }
        }

        private static string ResolveAdb()
        {
            // 1. Production Runtime layout: <AppDir>/Runtime/adb/adb.exe or <AppDir>/Runtime/adb.exe
            string runtimeSub = Path.Combine(AppPaths.RuntimeDir, "adb", "adb.exe");
            if (File.Exists(runtimeSub)) return Path.GetFullPath(runtimeSub);

            string runtimeFlat = Path.Combine(AppPaths.RuntimeDir, "adb.exe");
            if (File.Exists(runtimeFlat)) return Path.GetFullPath(runtimeFlat);

            // 2. Dev repo canonical toolchain (KR-01): walk up to find tools/android/adb/adb.exe
            // Checked BEFORE AppDir so stale binaries copied into bin/ never cause ADB version mismatch.
            var dir = new DirectoryInfo(AppPaths.AppDir);
            while (dir != null)
            {
                string devTarget = Path.Combine(dir.FullName, "tools", "android", "adb", "adb.exe");
                if (File.Exists(devTarget)) return Path.GetFullPath(devTarget);

                dir = dir.Parent;
            }

            // 3. Fallback: Base directory layout
            string appDirAdb = Path.Combine(AppPaths.AppDir, "adb.exe");
            if (File.Exists(appDirAdb)) return Path.GetFullPath(appDirAdb);

            return "adb.exe";
        }

        private static string ResolveScrcpy()
        {
            // 1. Production Runtime layout: <AppDir>/Runtime/scrcpy/scrcpy.exe or <AppDir>/Runtime/scrcpy.exe
            string runtimeSub = Path.Combine(AppPaths.RuntimeDir, "scrcpy", "scrcpy.exe");
            if (File.Exists(runtimeSub)) return Path.GetFullPath(runtimeSub);

            string runtimeFlat = Path.Combine(AppPaths.RuntimeDir, "scrcpy.exe");
            if (File.Exists(runtimeFlat)) return Path.GetFullPath(runtimeFlat);

            // 2. Dev repo canonical toolchain (KR-01): walk up to find tools/android/scrcpy/scrcpy.exe
            var dir = new DirectoryInfo(AppPaths.AppDir);
            while (dir != null)
            {
                string devTarget = Path.Combine(dir.FullName, "tools", "android", "scrcpy", "scrcpy.exe");
                if (File.Exists(devTarget)) return Path.GetFullPath(devTarget);

                dir = dir.Parent;
            }

            // 3. Fallback: Base directory layout
            string appDirScrcpy = Path.Combine(AppPaths.AppDir, "scrcpy.exe");
            if (File.Exists(appDirScrcpy)) return Path.GetFullPath(appDirScrcpy);

            return "scrcpy.exe";
        }

        /// <summary>
        /// Launches scrcpy in OTG HID mode to allow mouse/keyboard USB debugging authorization
        /// on development devices with unresponsive touchscreens.
        /// </summary>
        public static void LaunchOtgAuthorizeAssistant(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = ScrcpyPath,
                    Arguments = $"--otg -s {deviceId} --window-title \"ASC_OTG_AUTH_{deviceId}\"",
                    UseShellExecute = false
                };
                psi.EnvironmentVariables["ADB"] = AdbPath;
                System.Diagnostics.Process.Start(psi);
            }
            catch { }
        }
    }
}
