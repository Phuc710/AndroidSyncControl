using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AndroidSyncControl.Infrastructure.Host.Virtualization
{
    public enum HypervisorBackend
    {
        None = 0,
        Whpx = 1,
        AehdLegacy = 2,
    }

    public enum ProcessExecutionStatus
    {
        Success = 0,
        Timeout = 1,
        Cancelled = 2,
        ProcessFailure = 3,
        UnsupportedCapability = 4,
        UnexpectedError = 5,
    }

    public sealed record ProcessExecutionResult(
        ProcessExecutionStatus Status,
        int? ExitCode,
        string Stdout,
        string Stderr,
        string? ErrorMessage = null,
        long? PeakWorkingSetBytes = null);

    public sealed record HypervisorCapabilityReport(
        HypervisorBackend PreferredBackend,
        bool WhpxEnabled,
        bool AehdDetected,
        bool HardwareVirtualizationFirmwareEnabled,
        string Summary,
        ProcessExecutionStatus WhpxProbeStatus = ProcessExecutionStatus.Success,
        ProcessExecutionStatus FirmwareProbeStatus = ProcessExecutionStatus.Success,
        bool WhpxApiDllPresent = false);

    /// <summary>
    /// L1.2 — Hardware Virtualization Management.
    /// Uses direct Win32 native APIs (WinHvPlatform.dll WHvGetCapability, kernel32 IsProcessorFeaturePresent)
    /// and Windows Service Registry to verify WHPX, BIOS VT-x/AMD-V, and legacy AEHD with zero PowerShell spawns.
    /// Also provides deadlock-free RunProcessAsync for external virtualization tools (e.g., emulator -accel-check).
    /// </summary>
    public sealed class HypervisorCapabilityService
    {
        private const uint PF_VIRT_FIRMWARE_ENABLED = 21;
        private const uint WHvCapabilityCodeHypervisorPresent = 0x00000000;

        private readonly TimeSpan _cacheTtl;
        private readonly object _cacheLock = new();
        private HypervisorCapabilityReport? _cachedReport;
        private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

        public HypervisorCapabilityService(TimeSpan? cacheTtl = null)
        {
            _cacheTtl = cacheTtl ?? TimeSpan.FromMinutes(1);
        }

        public Task<HypervisorCapabilityReport> ProbeAsync(
            CancellationToken ct = default,
            TimeSpan? commandTimeout = null,
            bool forceRefresh = false)
        {
            ct.ThrowIfCancellationRequested();

            var now = DateTimeOffset.UtcNow;
            if (!forceRefresh)
            {
                lock (_cacheLock)
                {
                    if (_cachedReport is not null && (now - _cachedAt) < _cacheTtl)
                        return Task.FromResult(_cachedReport);
                }
            }

            // 1. Direct WinHvPlatform.dll native probe (verifies actual WHPX API availability, not merely VBS/HypervisorPresent)
            var (whpx, whpxDllPresent, whpxStatus) = ProbeWhpxNative();

            // 2. Direct kernel32 IsProcessorFeaturePresent(PF_VIRT_FIRMWARE_ENABLED)
            //    When WHPX is already active, firmware virtualization is guaranteed enabled even if masked in root partition.
            bool fwVirt = whpx || ProbeFirmwareVirtualizationNative();
            var fwStatus = ProcessExecutionStatus.Success;

            // 3. Legacy AEHD / GVM kernel driver registry check
            bool aehd = CheckServiceExists("gvm") || CheckServiceExists("aehd");

            HypervisorBackend preferred = whpx
                ? HypervisorBackend.Whpx
                : aehd
                    ? HypervisorBackend.AehdLegacy
                    : HypervisorBackend.None;

            string summary = preferred switch
            {
                HypervisorBackend.Whpx => "WHPX active via WinHvPlatform.dll (recommended Windows hypervisor backend).",
                HypervisorBackend.AehdLegacy => "Legacy AEHD detected (WHPX disabled; migrate to WHPX before EOL).",
                _ => "No hardware hypervisor detected; enable Windows Hypervisor Platform (WHPX) and BIOS VT-x/AMD-V.",
            };

            var report = new HypervisorCapabilityReport(
                preferred, whpx, aehd, fwVirt, summary, whpxStatus, fwStatus, whpxDllPresent);

            lock (_cacheLock)
            {
                _cachedReport = report;
                _cachedAt = now;
            }

            return Task.FromResult(report);
        }

        private static (bool Enabled, bool DllPresent, ProcessExecutionStatus Status) ProbeWhpxNative()
        {
            try
            {
                int hr = WHvGetCapability(
                    WHvCapabilityCodeHypervisorPresent,
                    out int isPresent,
                    sizeof(int),
                    out _);
                return (hr == 0 && isPresent != 0, true, ProcessExecutionStatus.Success);
            }
            catch (DllNotFoundException)
            {
                // WinHvPlatform.dll not present => Windows Hypervisor Platform feature is not installed
                return (false, false, ProcessExecutionStatus.Success);
            }
            catch (EntryPointNotFoundException)
            {
                return (false, true, ProcessExecutionStatus.UnsupportedCapability);
            }
            catch (Exception)
            {
                return (false, false, ProcessExecutionStatus.UnexpectedError);
            }
        }

        private static bool ProbeFirmwareVirtualizationNative()
        {
            try
            {
                return IsProcessorFeaturePresent(PF_VIRT_FIRMWARE_ENABLED);
            }
            catch
            {
                return false;
            }
        }

        [DllImport("WinHvPlatform.dll", ExactSpelling = true)]
        private static extern int WHvGetCapability(
            uint capabilityCode,
            out int capabilityBuffer,
            uint capabilityBufferSizeInBytes,
            out uint writtenSizeInBytes);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsProcessorFeaturePresent(uint processorFeature);

        /// <summary>
        /// Executes an external process asynchronously with concurrent stdout/stderr reading,
        /// strict timeout enforcement, child process tree termination, and OperationCanceledException propagation.
        /// </summary>
        public static async Task<ProcessExecutionResult> RunProcessAsync(
            string fileName,
            string arguments,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                throw new ArgumentException("Executable file name is required.", nameof(fileName));
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive.");

            ct.ThrowIfCancellationRequested();

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            Process? proc = null;
            try
            {
                proc = new Process { StartInfo = psi };
                if (!proc.Start())
                {
                    return new ProcessExecutionResult(
                        ProcessExecutionStatus.UnexpectedError, null, string.Empty, string.Empty, "Process failed to start.");
                }

                using var timeoutCts = new CancellationTokenSource(timeout);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
                var linkedToken = linkedCts.Token;

                // Concurrent stream reads prevent OS pipe buffer deadlocks
                Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(linkedToken);
                Task<string> stderrTask = proc.StandardError.ReadToEndAsync(linkedToken);
                Task exitTask = proc.WaitForExitAsync(linkedToken);

                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask, exitTask).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    SafeKillProcessTree(proc);
                    if (ct.IsCancellationRequested)
                        throw new OperationCanceledException(ct);

                    return new ProcessExecutionResult(
                        ProcessExecutionStatus.Timeout,
                        null,
                        string.Empty,
                        string.Empty,
                        $"Process '{fileName}' timed out after {timeout.TotalMilliseconds:F0} ms.");
                }

                string stdout = await stdoutTask.ConfigureAwait(false);
                string stderr = await stderrTask.ConfigureAwait(false);
                int exitCode = proc.ExitCode;
                long? peakWs = TryReadPeakWorkingSetBytes(proc);

                if (exitCode != 0)
                {
                    return new ProcessExecutionResult(
                        ProcessExecutionStatus.ProcessFailure,
                        exitCode,
                        stdout,
                        stderr,
                        $"Process exited with code {exitCode}.",
                        peakWs);
                }

                return new ProcessExecutionResult(ProcessExecutionStatus.Success, exitCode, stdout, stderr, null, peakWs);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return new ProcessExecutionResult(
                    ProcessExecutionStatus.UnsupportedCapability,
                    null,
                    string.Empty,
                    string.Empty,
                    ex.Message);
            }
            catch (Exception ex)
            {
                return new ProcessExecutionResult(
                    ProcessExecutionStatus.UnexpectedError,
                    null,
                    string.Empty,
                    string.Empty,
                    ex.Message);
            }
            finally
            {
                proc?.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_MEMORY_COUNTERS
        {
            public uint cb;
            public uint PageFaultCount;
            public nuint PeakWorkingSetSize;
            public nuint WorkingSetSize;
            public nuint QuotaPeakPagedPoolUsage;
            public nuint QuotaPagedPoolUsage;
            public nuint QuotaPeakNonPagedPoolUsage;
            public nuint QuotaNonPagedPoolUsage;
            public nuint PagefileUsage;
            public nuint PeakPagefileUsage;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool K32GetProcessMemoryInfo(IntPtr hProcess, out PROCESS_MEMORY_COUNTERS ppsmemCounters, uint cb);

        private static long? TryReadPeakWorkingSetBytes(Process proc)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var counters = new PROCESS_MEMORY_COUNTERS { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS>() };
                    if (K32GetProcessMemoryInfo(proc.Handle, out counters, counters.cb) && counters.PeakWorkingSetSize > 0)
                        return (long)counters.PeakWorkingSetSize;
                }
                return null;
            }
            catch (InvalidOperationException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }

        private static void SafeKillProcessTree(Process proc)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private static bool CheckServiceExists(string serviceName)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
                return key is not null;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (System.Security.SecurityException)
            {
                return false;
            }
        }
    }
}
