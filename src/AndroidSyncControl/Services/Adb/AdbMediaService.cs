using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure;

namespace AndroidSyncControl.Services.Adb
{
    /// <summary>
    /// Canonical service for media &amp; file transfer operations (screencap, pull/push, remote cleanup).
    /// </summary>
    public static class AdbMediaService
    {
        public static async Task<string> TakeScreenshotAsync(string deviceId, string? saveDir = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
            string targetDir = string.IsNullOrWhiteSpace(saveDir) ? AppPaths.ScreenshotsDir : saveDir;
            Directory.CreateDirectory(targetDir);

            string safeSerial = Regex.Replace(deviceId, @"[^A-Za-z0-9_.-]", "_");
            string fileName = $"Screen_{safeSerial}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png";
            string localPath = Path.Combine(targetDir, fileName);
            string remotePath = $"/sdcard/asc_shot_{safeSerial}.png";

            await AdbExecutor.RunAdbAsync(deviceId, $"shell screencap -p {remotePath}");
            await AdbExecutor.RunAdbAsync(deviceId, $"pull {remotePath} \"{localPath}\"");
            await AdbExecutor.RunAdbAsync(deviceId, $"shell rm -f {remotePath}");
            return localPath;
        }

        public static async Task PullAsync(string deviceId, string remotePath, string localPath, int timeoutMs = 60000)
        {
            await AdbExecutor.RunAdbAsync(deviceId, $"pull \"{remotePath}\" \"{localPath}\"", timeoutMs);
        }

        public static async Task PushAsync(string deviceId, string localPath, string remotePath, int timeoutMs = 60000)
        {
            await AdbExecutor.RunAdbAsync(deviceId, $"push \"{localPath}\" \"{remotePath}\"", timeoutMs);
        }

        public static async Task RemoveRemoteAsync(string deviceId, string remotePath)
        {
            await AdbExecutor.RunAdbAsync(deviceId, $"shell rm -rf {remotePath} 2>/dev/null");
        }
    }
}
