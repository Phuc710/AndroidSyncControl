using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AndroidSyncControl.Infrastructure.Host.Discovery
{
    public enum GpuClass
    {
        Unknown = 0,
        Integrated = 1,
        Discrete = 2,
        VirtualOrSoftware = 3,
    }

    public sealed record HostMemoryInfo(
        bool IsAvailable,
        long TotalPhysicalBytes,
        long AvailablePhysicalBytes,
        uint MemoryLoadPercent,
        string? DiagnosticError = null,
        long? CommitLimitBytes = null,
        long? CommittedBytes = null);

    public sealed record HostCpuInfo(
        string Architecture,
        int PhysicalCores,
        int LogicalCores,
        bool PhysicalCoreCountAvailable);

    public sealed record HostGpuAdapter(
        string Name,
        string DriverVersion,
        long AdapterRamBytes,
        bool IsDiscrete,
        GpuClass Classification = GpuClass.Unknown,
        bool IsVramAccurate64Bit = false,
        long SharedSystemMemoryBytes = 0,
        uint VendorId = 0,
        uint DeviceId = 0,
        bool IsSoftwareAdapter = false,
        bool IsDxgiVerified = false);

    public sealed record HostDiskInfo(
        string RootPath,
        long TotalBytes,
        long FreeBytes,
        bool IsAvailable = true);

    public sealed record HostHardwareSnapshot(
        string OsVersion,
        string CpuArchitecture,
        int LogicalCores,
        long TotalMemoryBytes,
        long AvailableMemoryBytes,
        IReadOnlyList<HostGpuAdapter> GpuAdapters,
        HostDiskInfo SystemDrive,
        DateTimeOffset CapturedAt,
        HostMemoryInfo? Memory = null,
        HostCpuInfo? Cpu = null)
    {
        public HostMemoryInfo MemoryInfo => Memory ?? new HostMemoryInfo(
            IsAvailable: TotalMemoryBytes > 0 && AvailableMemoryBytes >= 0,
            TotalPhysicalBytes: TotalMemoryBytes,
            AvailablePhysicalBytes: AvailableMemoryBytes,
            MemoryLoadPercent: TotalMemoryBytes > 0
                ? (uint)Math.Clamp(Math.Round((1.0 - (double)AvailableMemoryBytes / TotalMemoryBytes) * 100.0), 0, 100)
                : 0);

        public HostCpuInfo CpuInfo => Cpu ?? new HostCpuInfo(
            Architecture: CpuArchitecture,
            PhysicalCores: 0,
            LogicalCores: LogicalCores,
            PhysicalCoreCountAvailable: false);

        public bool HasKnownGpuCapability => GpuAdapters.Count > 0;
    }

    /// <summary>
    /// L1.1 — Host Hardware Discovery using Win32 P/Invoke (GlobalMemoryStatusEx,
    /// GetLogicalProcessorInformationEx) and Windows Display Class Registry (64-bit qwMemorySize).
    /// Splits static capability caching from fast dynamic resource refresh — zero subprocess spawns.
    /// </summary>
    public sealed class HostHardwareDiscovery : IDisposable
    {
        private const string DisplayClassRegKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

        private readonly TimeSpan _staticCacheTtl;
        private readonly TimeSpan _dynamicCacheTtl;
        private readonly SemaphoreSlim _gate = new(1, 1);

        private HostCpuInfo? _cachedCpu;
        private IReadOnlyList<HostGpuAdapter>? _cachedGpus;
        private DateTimeOffset _staticCapturedAt = DateTimeOffset.MinValue;
        private volatile HostHardwareSnapshot? _lastSnapshot;
        private int _disposed;

        public HostHardwareDiscovery(TimeSpan? staticCacheTtl = null, TimeSpan? dynamicCacheTtl = null)
        {
            _staticCacheTtl = staticCacheTtl ?? TimeSpan.FromMinutes(5);
            _dynamicCacheTtl = dynamicCacheTtl ?? TimeSpan.FromSeconds(1);
        }

        public async Task<HostHardwareSnapshot> DiscoverAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var now = DateTimeOffset.UtcNow;
            var cached = _lastSnapshot;
            if (!forceRefresh && cached is not null && cached.MemoryInfo.IsAvailable && (now - cached.CapturedAt) < _dynamicCacheTtl)
                return cached;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

                now = DateTimeOffset.UtcNow;
                cached = _lastSnapshot;
                if (!forceRefresh && cached is not null && cached.MemoryInfo.IsAvailable && (now - cached.CapturedAt) < _dynamicCacheTtl)
                    return cached;

                ct.ThrowIfCancellationRequested();

                // Static capabilities: CPU topology & DXGI/Registry GPU adapters (cached longer to avoid repeated probes)
                if (forceRefresh || _cachedCpu is null || _cachedGpus is null || (now - _staticCapturedAt) >= _staticCacheTtl)
                {
                    _cachedCpu = QueryCpuInfo();
                    _cachedGpus = QueryGpuAdapters();
                    _staticCapturedAt = now;
                }

                // Dynamic resources: physical memory & free disk space (sub-millisecond Win32 queries)
                var mem = QueryMemoryInfo();
                var drive = QueryDriveInfo(AppContext.BaseDirectory);

                var snapshot = new HostHardwareSnapshot(
                    OsVersion: Environment.OSVersion.VersionString,
                    CpuArchitecture: _cachedCpu.Architecture,
                    LogicalCores: _cachedCpu.LogicalCores,
                    TotalMemoryBytes: mem.IsAvailable ? mem.TotalPhysicalBytes : 0,
                    AvailableMemoryBytes: mem.IsAvailable ? mem.AvailablePhysicalBytes : 0,
                    GpuAdapters: _cachedGpus,
                    SystemDrive: drive,
                    CapturedAt: now,
                    Memory: mem,
                    Cpu: _cachedCpu);

                // Never cache transient memory discovery failures indefinitely
                if (mem.IsAvailable)
                    _lastSnapshot = snapshot;

                return snapshot;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Refreshes ONLY dynamic host resources (live physical RAM via GlobalMemoryStatusEx + disk free space)
        /// while reusing cached static CPU/GPU topology — guarantees fresh launch-time memory admission in &lt;0.1 ms
        /// without triggering DXGI or Registry re-probing.
        /// </summary>
        public async Task<HostHardwareSnapshot> DiscoverDynamicOnlyAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            // If static capabilities aren't cached yet, perform full discovery once
            if (_cachedCpu is null || _cachedGpus is null)
                return await DiscoverAsync(forceRefresh: false, ct).ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;
            var mem = QueryMemoryInfo();
            var drive = QueryDriveInfo(AppContext.BaseDirectory);

            var snapshot = new HostHardwareSnapshot(
                OsVersion: Environment.OSVersion.VersionString,
                CpuArchitecture: _cachedCpu.Architecture,
                LogicalCores: _cachedCpu.LogicalCores,
                TotalMemoryBytes: mem.IsAvailable ? mem.TotalPhysicalBytes : 0,
                AvailableMemoryBytes: mem.IsAvailable ? mem.AvailablePhysicalBytes : 0,
                GpuAdapters: _cachedGpus,
                SystemDrive: drive,
                CapturedAt: now,
                Memory: mem,
                Cpu: _cachedCpu);

            if (mem.IsAvailable)
                _lastSnapshot = snapshot;

            return snapshot;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // Wait for any in-flight discovery holding _gate before disposing synchronization primitive
            _gate.Wait();
            try
            {
                _lastSnapshot = null;
            }
            finally
            {
                _gate.Release();
                _gate.Dispose();
            }
        }

        // ── Win32 Memory Discovery (GlobalMemoryStatusEx) ─────────────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        /// <summary>
        /// Queries real Windows physical memory via GlobalMemoryStatusEx.
        /// Never substitutes GC.GetGCMemoryInfo() on failure — marks capability unavailable instead.
        /// </summary>
        public static HostMemoryInfo QueryMemoryInfo()
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
            {
                long? commitLimit = mem.ullTotalPageFile > 0 ? (long)mem.ullTotalPageFile : null;
                long? committed = mem.ullTotalPageFile >= mem.ullAvailPageFile && mem.ullTotalPageFile > 0
                    ? (long)(mem.ullTotalPageFile - mem.ullAvailPageFile)
                    : null;
                return new HostMemoryInfo(
                    IsAvailable: true,
                    TotalPhysicalBytes: (long)mem.ullTotalPhys,
                    AvailablePhysicalBytes: (long)mem.ullAvailPhys,
                    MemoryLoadPercent: mem.dwMemoryLoad,
                    DiagnosticError: null,
                    CommitLimitBytes: commitLimit,
                    CommittedBytes: committed);
            }

            int err = Marshal.GetLastWin32Error();
            return new HostMemoryInfo(
                IsAvailable: false,
                TotalPhysicalBytes: 0,
                AvailablePhysicalBytes: 0,
                MemoryLoadPercent: 0,
                DiagnosticError: $"GlobalMemoryStatusEx failed (Win32 error {err}).");
        }

        // ── Win32 CPU Topology Discovery (GetLogicalProcessorInformationEx) ───

        private const int RelationProcessorCore = 0;
        private const int ErrorInsufficientBuffer = 122;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLogicalProcessorInformationEx(
            int relationshipType,
            IntPtr buffer,
            ref uint returnedLength);

        public static HostCpuInfo QueryCpuInfo()
        {
            string arch = RuntimeInformation.OSArchitecture.ToString();
            int logical = Environment.ProcessorCount;
            uint len = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || len == 0)
            {
                return new HostCpuInfo(arch, 0, logical, PhysicalCoreCountAvailable: false);
            }

            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buf, ref len))
                    return new HostCpuInfo(arch, 0, logical, PhysicalCoreCountAvailable: false);

                int physicalCores = 0;
                long offset = 0;
                while (offset + 8 <= len)
                {
                    // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX header: int Relationship (4B) + uint Size (4B)
                    int rel = Marshal.ReadInt32(buf, (int)offset);
                    int size = Marshal.ReadInt32(buf, (int)offset + 4);
                    if (size <= 0) break;
                    if (rel == RelationProcessorCore) physicalCores++;
                    offset += size;
                }

                return new HostCpuInfo(
                    arch,
                    physicalCores,
                    logical,
                    PhysicalCoreCountAvailable: physicalCores > 0);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        // ── Drive Discovery ───────────────────────────────────────────────────

        public static HostDiskInfo QueryDriveInfo(string path)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(path)) ?? "C:\\";
                var info = new DriveInfo(root);
                if (info.IsReady)
                    return new HostDiskInfo(info.Name, info.TotalSize, info.AvailableFreeSpace, IsAvailable: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new HostDiskInfo("C:\\", 0, 0, IsAvailable: false);
        }

        // ── Native DXGI Adapter Enumeration (dxgi.dll) + Registry Enrichment ──

        private const uint DxgiAdapterFlagSoftware = 0x2;
        private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiAdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public nuint DedicatedVideoMemory;
            public nuint DedicatedSystemMemory;
            public nuint SharedSystemMemory;
            public long AdapterLuid;
            public uint Flags;
        }

        [ComImport]
        [Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDxgiFactory1
        {
            int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
            int GetParent(ref Guid riid, out IntPtr parent);
            int EnumAdapters(uint adapter, out IntPtr ppAdapter);
            int MakeWindowAssociation(IntPtr windowHandle, uint flags);
            int GetWindowAssociation(out IntPtr windowHandle);
            int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
            int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
            [PreserveSig]
            int EnumAdapters1(uint adapter, [MarshalAs(UnmanagedType.Interface)] out IDxgiAdapter1? ppAdapter);
            [PreserveSig]
            [return: MarshalAs(UnmanagedType.Bool)]
            bool IsCurrent();
        }

        [ComImport]
        [Guid("29038f61-3839-4626-91fd-086879011a05")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDxgiAdapter1
        {
            int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
            int GetParent(ref Guid riid, out IntPtr parent);
            int EnumOutputs(uint output, out IntPtr ppOutput);
            int GetDesc(IntPtr pDesc);
            int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
            [PreserveSig]
            int GetDesc1(out DxgiAdapterDesc1 pDesc);
        }

        [DllImport("dxgi.dll", ExactSpelling = true)]
        private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDxgiFactory1? ppFactory);

        /// <summary>
        /// Canonical GPU adapter discovery: prioritizes Windows DXGI (IDXGIFactory1::EnumAdapters1) for
        /// accurate 64-bit Dedicated VRAM, Shared System Memory, Vendor/Device IDs, and Software flag,
        /// enriched with WDDM DriverVersion from Display Class Registry. Falls back to Registry if DXGI fails.
        /// </summary>
        public static IReadOnlyList<HostGpuAdapter> QueryGpuAdapters()
        {
            var regAdapters = QueryGpuAdaptersFromRegistry();
            var dxgiAdapters = QueryGpuAdaptersFromDxgi(regAdapters);
            return dxgiAdapters.Count > 0 ? dxgiAdapters : regAdapters;
        }

        public static IReadOnlyList<HostGpuAdapter> QueryGpuAdaptersFromDxgi(IReadOnlyList<HostGpuAdapter>? registryEnrichment = null)
        {
            var result = new List<HostGpuAdapter>();
            if (!OperatingSystem.IsWindows()) return result;

            IDxgiFactory1? factory = null;
            try
            {
                Guid iid = typeof(IDxgiFactory1).GUID;
                int hr = CreateDXGIFactory1(ref iid, out factory);
                if (hr < 0 || factory is null) return result;

                uint idx = 0;
                var seenLuids = new HashSet<long>();
                while (idx < 32)
                {
                    IDxgiAdapter1? adapter = null;
                    try
                    {
                        int enumHr = factory.EnumAdapters1(idx, out adapter);
                        if (enumHr == DxgiErrorNotFound || enumHr < 0 || adapter is null)
                            break;

                        if (adapter.GetDesc1(out var desc) >= 0)
                        {
                            if (!seenLuids.Add(desc.AdapterLuid))
                                continue;

                            string name = (desc.Description ?? string.Empty).Trim();
                            long dedicatedVram = (long)desc.DedicatedVideoMemory;
                            long sharedMem = (long)desc.SharedSystemMemory;
                            bool isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0;

                            string drvVer = string.Empty;
                            if (registryEnrichment is not null)
                            {
                                var regMatch = registryEnrichment.FirstOrDefault(r =>
                                    string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
                                if (regMatch is not null)
                                    drvVer = regMatch.DriverVersion;
                            }

                            GpuClass gpuClass = ClassifyDxgiAdapter(name, desc.VendorId, dedicatedVram, isSoftware);
                            result.Add(new HostGpuAdapter(
                                Name: name,
                                DriverVersion: drvVer,
                                AdapterRamBytes: dedicatedVram,
                                IsDiscrete: gpuClass == GpuClass.Discrete,
                                Classification: gpuClass,
                                IsVramAccurate64Bit: true,
                                SharedSystemMemoryBytes: sharedMem,
                                VendorId: desc.VendorId,
                                DeviceId: desc.DeviceId,
                                IsSoftwareAdapter: isSoftware,
                                IsDxgiVerified: true));
                        }
                    }
                    finally
                    {
                        if (adapter is not null) Marshal.ReleaseComObject(adapter);
                    }
                    idx++;
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (COMException) { }
            finally
            {
                if (factory is not null) Marshal.ReleaseComObject(factory);
            }

            return result;
        }

        public static GpuClass ClassifyDxgiAdapter(string name, uint vendorId, long dedicatedVramBytes, bool isSoftwareFlag)
        {
            if (isSoftwareFlag || vendorId == 0x1414) // 0x1414 = Microsoft Basic Render Driver
                return GpuClass.VirtualOrSoftware;

            string low = (name ?? string.Empty).ToLowerInvariant();
            if (low.Contains("virtual") || low.Contains("basic display") || low.Contains("indirect"))
                return GpuClass.VirtualOrSoftware;

            // Vendor + Dedicated VRAM classification (never relies on hardcoded model names)
            if (vendorId == 0x10DE) // NVIDIA
                return GpuClass.Discrete;

            if (vendorId == 0x1002 || vendorId == 0x8086) // AMD or Intel
                return dedicatedVramBytes >= 2L * 1024 * 1024 * 1024 ? GpuClass.Discrete : GpuClass.Integrated;

            return dedicatedVramBytes >= 2L * 1024 * 1024 * 1024 ? GpuClass.Discrete : GpuClass.Unknown;
        }

        // ── GPU Discovery via Display Class Registry (True 64-bit VRAM) ───────

        public static IReadOnlyList<HostGpuAdapter> QueryGpuAdaptersFromRegistry()
        {
            var result = new List<HostGpuAdapter>();
            try
            {
                using var classKey = Registry.LocalMachine.OpenSubKey(DisplayClassRegKey);
                if (classKey is null) return result;

                foreach (string subName in classKey.GetSubKeyNames())
                {
                    if (subName.Length != 4 || !int.TryParse(subName, out _)) continue;
                    using var sub = classKey.OpenSubKey(subName);
                    if (sub is null) continue;

                    string name = (sub.GetValue("DriverDesc") as string)?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string drvVer = (sub.GetValue("DriverVersion") as string)?.Trim() ?? string.Empty;
                    string matchId = (sub.GetValue("MatchingDeviceId") as string)?.ToUpperInvariant() ?? string.Empty;

                    var (vramBytes, isAccurate64) = ReadVramBytes(sub);
                    GpuClass gpuClass = ClassifyAdapter(name, matchId, vramBytes, isAccurate64);

                    result.Add(new HostGpuAdapter(
                        Name: name,
                        DriverVersion: drvVer,
                        AdapterRamBytes: vramBytes,
                        IsDiscrete: gpuClass == GpuClass.Discrete,
                        Classification: gpuClass,
                        IsVramAccurate64Bit: isAccurate64));
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            return result;
        }

        private static (long Bytes, bool IsAccurate64Bit) ReadVramBytes(RegistryKey sub)
        {
            // 64-bit accurate VRAM value written by modern WDDM drivers
            object? qw = sub.GetValue("HardwareInformation.qwMemorySize");
            if (qw is long l && l > 0) return (l, true);
            if (qw is byte[] qb && qb.Length >= 8)
            {
                long val = BitConverter.ToInt64(qb, 0);
                if (val > 0) return (val, true);
            }

            // Legacy 32-bit value (unreliable above 4 GB — explicitly flagged as not 64-bit accurate)
            object? dw = sub.GetValue("HardwareInformation.MemorySize");
            if (dw is int i && i > 0) return (i, false);
            if (dw is byte[] db && db.Length >= 4)
            {
                uint val = BitConverter.ToUInt32(db, 0);
                if (val > 0) return (val, false);
            }
            return (0, false);
        }

        public static GpuClass ClassifyAdapter(string name, string matchingDeviceId, long vramBytes, bool isVramAccurate64Bit)
        {
            string low = name.ToLowerInvariant();
            if (low.Contains("virtual") || low.Contains("basic display") || low.Contains("microsoft basic") || low.Contains("indirect"))
                return GpuClass.VirtualOrSoftware;

            // PCI vendor classification without hardcoding individual GPU model names:
            // VEN_10DE (NVIDIA) is discrete; VEN_8086 (Intel) integrated unless Arc/dedicated >= 2GB;
            // VEN_1002 (AMD) integrated APU typically <= 1GB dedicated VRAM, discrete dGPU >= 2GB.
            if (matchingDeviceId.Contains("VEN_10DE"))
                return GpuClass.Discrete;

            if (matchingDeviceId.Contains("VEN_1002"))
            {
                if (isVramAccurate64Bit && vramBytes >= 2L * 1024 * 1024 * 1024)
                    return GpuClass.Discrete;
                return GpuClass.Integrated;
            }

            if (matchingDeviceId.Contains("VEN_8086"))
            {
                if (isVramAccurate64Bit && vramBytes >= 2L * 1024 * 1024 * 1024)
                    return GpuClass.Discrete;
                return GpuClass.Integrated;
            }

            return GpuClass.Unknown;
        }
    }
}
