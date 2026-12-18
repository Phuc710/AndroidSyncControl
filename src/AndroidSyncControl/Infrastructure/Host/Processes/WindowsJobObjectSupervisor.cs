using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AndroidSyncControl.Infrastructure.Host.Processes
{
    public sealed record ProcessLifecyclePolicy
    {
        public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(30);
        public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);
        public int MaxRecoveryRetries { get; init; } = 3;
        public TimeSpan RecoveryBaseBackoff { get; init; } = TimeSpan.FromSeconds(2);

        public void Validate()
        {
            if (StartupTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(StartupTimeout));
            if (ShutdownTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ShutdownTimeout));
            if (MaxRecoveryRetries < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxRecoveryRetries));
            if (RecoveryBaseBackoff <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(RecoveryBaseBackoff));
        }
    }

    public sealed record ProcessIdentity(
        int Pid,
        DateTime StartTimeUtc,
        string ProcessName,
        string OwnerInstanceId);

    public sealed record OwnedProcessRecord(
        ProcessIdentity Identity,
        DateTimeOffset AttachedAtUtc,
        bool IsActive,
        string? LastError = null);

    /// <summary>
    /// SafeHandle owning a Win32 Job Object kernel handle with deterministic CloseHandle cleanup.
    /// </summary>
    public sealed class SafeJobObjectHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobObjectHandle() : base(ownsHandle: true) { }

        internal SafeJobObjectHandle(IntPtr existingHandle, bool ownsHandle) : base(ownsHandle)
        {
            SetHandle(existingHandle);
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);
    }

    /// <summary>
    /// L1.8 — Win32 Job Object Process Tree Supervisor (KR-02).
    /// Owns a SafeJobObjectHandle with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, verifies process ownership
    /// by (Pid, StartTimeUtc) to prevent PID-recycling accidents, and integrates with InstanceLifecycleStateMachine.
    /// </summary>
    public sealed class WindowsJobObjectSupervisor : IDisposable
    {
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const int JobObjectExtendedLimitInformation = 9;

        private readonly object _lifecycleLock = new();
        private readonly ConcurrentDictionary<int, OwnedProcessRecord> _owned = new();
        private readonly SafeJobObjectHandle _jobHandle;
        private readonly ProcessLifecyclePolicy _policy;
        private int _disposed;

        public ProcessLifecyclePolicy Policy => _policy;
        public int LastWin32Error { get; private set; }
        public string? LastErrorMessage { get; private set; }
        public bool IsActive => Volatile.Read(ref _disposed) == 0 && !_jobHandle.IsInvalid && !_jobHandle.IsClosed;

        public IReadOnlyCollection<OwnedProcessRecord> OwnedProcesses => _owned.Values.ToArray();

        public WindowsJobObjectSupervisor(ProcessLifecyclePolicy? policy = null)
        {
            _policy = policy ?? new ProcessLifecyclePolicy();
            _policy.Validate();

            _jobHandle = CreateJobObject(IntPtr.Zero, null);
            if (_jobHandle.IsInvalid)
            {
                LastWin32Error = Marshal.GetLastWin32Error();
                LastErrorMessage = new Win32Exception(LastWin32Error).Message;
                return;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JobObjectLimitKillOnJobClose,
                },
            };

            int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(_jobHandle, JobObjectExtendedLimitInformation, ptr, (uint)length))
                {
                    LastWin32Error = Marshal.GetLastWin32Error();
                    LastErrorMessage = new Win32Exception(LastWin32Error).Message;
                    _jobHandle.Dispose();
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        public bool AttachProcess(Process process, string ownerInstanceId = "default")
        {
            if (process is null) throw new ArgumentNullException(nameof(process));
            if (!IsActive)
            {
                LastErrorMessage = "Job Object supervisor is inactive or disposed.";
                return false;
            }
            if (process.HasExited)
            {
                LastErrorMessage = $"Process {process.Id} has already exited.";
                return false;
            }

            try
            {
                DateTime startUtc = process.StartTime.ToUniversalTime();
                string procName = process.ProcessName;
                int pid = process.Id;

                if (!AssignProcessToJobObject(_jobHandle, process.Handle))
                {
                    LastWin32Error = Marshal.GetLastWin32Error();
                    LastErrorMessage = new Win32Exception(LastWin32Error).Message;
                    return false;
                }

                var identity = new ProcessIdentity(pid, startUtc, procName, ownerInstanceId);
                _owned[pid] = new OwnedProcessRecord(identity, DateTimeOffset.UtcNow, IsActive: true);
                return true;
            }
            catch (InvalidOperationException ex)
            {
                LastErrorMessage = ex.Message;
                return false;
            }
            catch (Win32Exception ex)
            {
                LastWin32Error = ex.NativeErrorCode;
                LastErrorMessage = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Verifies process ownership by matching both PID and StartTimeUtc (immune to Windows PID reuse).
        /// </summary>
        public bool VerifyOwnership(Process process)
        {
            if (process is null) return false;
            try
            {
                if (!_owned.TryGetValue(process.Id, out var rec)) return false;
                DateTime actualStart = process.StartTime.ToUniversalTime();
                return rec.Identity.Pid == process.Id &&
                       Math.Abs((rec.Identity.StartTimeUtc - actualStart).TotalMilliseconds) < 50.0;
            }
            catch (InvalidOperationException) { return false; }
            catch (Win32Exception) { return false; }
        }

        /// <summary>
        /// Gracefully stops and, if needed, force-terminates ONLY an owned &amp; identity-verified process.
        /// Never terminates unrelated or PID-recycled processes.
        /// </summary>
        public async Task<bool> TerminateOwnedProcessAsync(
            Process process,
            TimeSpan? gracefulTimeout = null,
            CancellationToken ct = default)
        {
            if (process is null || !VerifyOwnership(process))
                return false;

            var timeout = gracefulTimeout ?? _policy.ShutdownTimeout;
            int pid = process.Id;

            try
            {
                if (!process.HasExited)
                {
                    try { process.CloseMainWindow(); } catch (InvalidOperationException) { }

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(timeout);
                    try
                    {
                        await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Graceful window expired — bounded forced tree termination
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync(ct).ConfigureAwait(false);
                    }
                }

                if (_owned.TryGetValue(pid, out var rec))
                    _owned[pid] = rec with { IsActive = false };
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LastErrorMessage = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Single-owner supervised startup coordinated with InstanceLifecycleStateMachine.
        /// Marks Running ONLY after readinessCheck confirms readiness; wires event-driven unexpected exit detection.
        /// </summary>
        public async Task<Process?> StartSupervisedAsync(
            string instanceId,
            ProcessStartInfo startInfo,
            InstanceLifecycleStateMachine fsm,
            Func<Process, CancellationToken, Task<bool>> readinessCheck,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(startInfo);
            ArgumentNullException.ThrowIfNull(fsm);
            ArgumentNullException.ThrowIfNull(readinessCheck);

            if (!IsActive)
                throw new ObjectDisposedException(nameof(WindowsJobObjectSupervisor));

            lock (_lifecycleLock)
            {
                if (fsm.State != InstanceState.Stopped && fsm.State != InstanceState.Recovering)
                    return null; // Prevent duplicate concurrent startup
                if (!fsm.TryTransition(InstanceState.Initializing, $"Starting {instanceId}"))
                    return null;
            }

            Process? proc = null;
            try
            {
                proc = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                if (!proc.Start())
                {
                    fsm.TryTransition(InstanceState.Failed, "Process.Start returned false.");
                    proc.Dispose();
                    return null;
                }

                if (!AttachProcess(proc, instanceId))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    fsm.TryTransition(InstanceState.Failed, LastErrorMessage ?? "Job Object attach failed.");
                    proc.Dispose();
                    return null;
                }

                fsm.TryTransition(InstanceState.Booting, $"PID {proc.Id} attached to Job Object.");

                // Event-driven unexpected exit monitor (zero busy polling)
                int monitoredPid = proc.Id;
                proc.Exited += (_, _) =>
                {
                    if (_owned.TryGetValue(monitoredPid, out var rec))
                        _owned[monitoredPid] = rec with { IsActive = false };

                    var snap = fsm.GetSnapshot();
                    if (snap.State is InstanceState.Booting or InstanceState.Running)
                        fsm.TryTransition(InstanceState.Failed, $"Process {monitoredPid} exited unexpectedly.");
                };

                using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                startupCts.CancelAfter(_policy.StartupTimeout);

                bool ready = await readinessCheck(proc, startupCts.Token).ConfigureAwait(false);
                if (!ready || proc.HasExited)
                {
                    await TerminateOwnedProcessAsync(proc, TimeSpan.FromMilliseconds(200), CancellationToken.None).ConfigureAwait(false);
                    fsm.TryTransition(InstanceState.Failed, "Readiness check failed or process exited during boot.");
                    proc.Dispose();
                    return null;
                }

                fsm.TryTransition(InstanceState.Running, $"PID {proc.Id} verified ready.");
                return proc;
            }
            catch (OperationCanceledException)
            {
                if (proc is not null)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    proc.Dispose();
                }
                fsm.TryTransition(InstanceState.Failed, ct.IsCancellationRequested ? "Startup cancelled." : "Startup timed out.");
                if (ct.IsCancellationRequested) throw;
                return null;
            }
            catch (Exception ex)
            {
                if (proc is not null)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    proc.Dispose();
                }
                LastErrorMessage = ex.Message;
                fsm.TryTransition(InstanceState.Failed, ex.Message);
                return null;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _jobHandle.Dispose();
            foreach (var kv in _owned)
                _owned[kv.Key] = kv.Value with { IsActive = false };
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeJobObjectHandle CreateJobObject(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            SafeJobObjectHandle hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeJobObjectHandle hJob, IntPtr hProcess);
    }
}
