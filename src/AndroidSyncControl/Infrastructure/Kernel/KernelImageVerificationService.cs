using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.Kernel
{
    public enum KernelVerificationStatus
    {
        NotTested = 0,
        Unknown = 1,
        Valid = 2,
        Invalid = 3,
        Unsupported = 4,
    }

    public enum KernelBinaryFormat
    {
        Unknown = 0,
        LinuxX86BzImage = 1,
        LinuxArm64Image = 2,
        GzipCompressedKernel = 3,
        ElfKernel = 4,
        Unrecognized = 5,
    }

    public enum KernelVerificationMode
    {
        MetadataOnly = 0,
        FullIntegrity = 1,
    }

    public sealed record KernelHeaderMetadata(
        KernelBinaryFormat Format,
        string? DetectedBinaryArchitecture,
        string? ExtractedKernelVersion,
        string? BootProtocolVersion);

    public sealed record SystemImageProvenance(
        bool HasSourceProperties,
        bool HasPackageXml,
        bool HasVerifiedBootParams,
        string? VendorDisplay,
        string? PackageRevision,
        string? RequiredEmulatorVersion,
        string? DeclaredApiLevel,
        string? DeclaredAbi,
        string? DeclaredTagId,
        bool HasNonStockAuxiliaryFiles,
        IReadOnlyList<string> NonStockAuxiliaryFiles);

    public sealed record KernelImageVerificationReport(
        string SystemImagePath,
        string? KernelArtifactPath,
        string? KernelArtifactName,
        KernelVerificationStatus OverallStaticStatus,
        KernelVerificationStatus ArtifactAvailabilityStatus,
        KernelVerificationStatus ArchitectureCompatibilityStatus,
        KernelVerificationStatus SystemImageCompatibilityStatus,
        KernelVerificationStatus EmulatorCompatibilityStatus,
        KernelVerificationStatus IntegrityVerificationStatus,
        KernelVerificationStatus RuntimeVerificationStatus,
        KernelHeaderMetadata HeaderMetadata,
        SystemImageProvenance Provenance,
        long KernelLogicalSizeBytes,
        long KernelPhysicalSizeBytes,
        string? KernelSha256,
        bool LowMemoryBackpressureActive,
        bool BackgroundWorkDeferred,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset VerifiedAtUtc,
        long VerificationDurationMs);

    /// <summary>
    /// L3.1 — Linux Kernel Compatibility &amp; System Image Verification Service.
    /// Read-only inspection of official Android SDK kernel artifacts (kernel-ranchu / kernel-ranchu-64)
    /// using bounded 4 KB header reads (Linux x86 bzImage Boot Protocol / ARM64 Image / ELF / Gzip),
    /// official source.properties provenance parsing, L1 ArrayPool streaming SHA-256 integrity checks,
    /// version-aware caching, single-flight concurrency, and low-memory background deferral.
    /// Never modifies kernel binaries, never fabricates runtime kernel verification.
    /// </summary>
    public sealed class KernelImageVerificationService : IDisposable
    {
        private const int MaxHeaderReadBytes = 4096;
        private const int MaxCacheEntries = 64;

        private static readonly string[] OfficialKernelArtifactCandidates =
        {
            "kernel-ranchu",
            "kernel-ranchu-64",
            "kernel-qemu2",
        };

        private readonly SnapshotIntegrityManager _storageManager;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly HostInfrastructureController? _hostController;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, (string VersionKey, KernelImageVerificationReport Report)> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _verificationsExecuted;
        private int _cacheHits;
        private int _disposed;

        public int VerificationsExecuted => Volatile.Read(ref _verificationsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);
        public int CacheCount => _cache.Count;

        public KernelImageVerificationService(
            SnapshotIntegrityManager storageManager,
            AndroidSdkDiscoveryService sdkDiscovery,
            HostInfrastructureController? hostController = null)
        {
            _storageManager = storageManager ?? throw new ArgumentNullException(nameof(storageManager));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _hostController = hostController;
        }

        public void InvalidateCache() => _cache.Clear();

        /// <summary>
        /// Inspects a Linux kernel binary header using a bounded 4 KB read (never loads kernel into RAM).
        /// Extracts format, architecture (when provable from header), and exact bzImage version string.
        /// </summary>
        public static KernelHeaderMetadata InspectKernelHeaderBounded(string kernelFilePath)
        {
            if (string.IsNullOrWhiteSpace(kernelFilePath) || !File.Exists(kernelFilePath))
                return new KernelHeaderMetadata(KernelBinaryFormat.Unknown, null, null, null);

            byte[] buf = new byte[MaxHeaderReadBytes];
            int bytesRead;
            string? seekedVersion = null;
            try
            {
                using var fs = new FileStream(kernelFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, MaxHeaderReadBytes, FileOptions.SequentialScan);
                bytesRead = fs.Read(buf, 0, buf.Length);

                // In real Linux x86_64 bzImage (protocol 2.15), kernel_version offset (0x200 + verOff)
                // frequently sits in the 16 KB setup header beyond 4 KB. Seek directly and read <= 256 bytes.
                if (bytesRead >= 0x220 &&
                    buf[0x202] == (byte)'H' && buf[0x203] == (byte)'d' && buf[0x204] == (byte)'r' && buf[0x205] == (byte)'S')
                {
                    ushort verOff = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0x20E, 2));
                    if (verOff > 0)
                    {
                        int absOffset = 0x200 + verOff;
                        if (absOffset >= bytesRead && absOffset < 65536 && absOffset < fs.Length)
                        {
                            fs.Seek(absOffset, SeekOrigin.Begin);
                            byte[] verBuf = new byte[256];
                            int verRead = fs.Read(verBuf, 0, verBuf.Length);
                            if (verRead > 0)
                                seekedVersion = ReadNullTerminatedAscii(verBuf, 0, verRead);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new KernelHeaderMetadata(KernelBinaryFormat.Unknown, null, null, null);
            }

            if (bytesRead < 4)
                return new KernelHeaderMetadata(KernelBinaryFormat.Unrecognized, null, null, null);

            // 1. Linux x86/x86_64 bzImage Boot Protocol (offset 0x202 == "HdrS", offset 0x1FE == 0x55 0xAA)
            if (bytesRead >= 0x220 &&
                buf[0x202] == (byte)'H' && buf[0x203] == (byte)'d' && buf[0x204] == (byte)'r' && buf[0x205] == (byte)'S')
            {
                ushort proto = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0x206, 2));
                string protoStr = $"{proto >> 8}.{proto & 0xFF}";

                ushort verOff = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0x20E, 2));
                string? extractedVer = seekedVersion;
                if (extractedVer is null && verOff > 0)
                {
                    int absOffset = 0x200 + verOff;
                    if (absOffset >= 0 && absOffset < bytesRead)
                        extractedVer = ReadNullTerminatedAscii(buf, absOffset, Math.Min(bytesRead - absOffset, 256));
                }

                // xloadflags (offset 0x236) bit 0 = XLF_KERNEL_64 (64-bit x86_64 kernel)
                string arch = "x86";
                if (bytesRead >= 0x238)
                {
                    ushort xloadflags = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0x236, 2));
                    if ((xloadflags & 0x0001) != 0)
                        arch = "x86_64";
                }
                else if (extractedVer is not null && extractedVer.Contains("x86_64", StringComparison.OrdinalIgnoreCase))
                {
                    arch = "x86_64";
                }

                return new KernelHeaderMetadata(KernelBinaryFormat.LinuxX86BzImage, arch, extractedVer, protoStr);
            }

            // 2. Uncompressed Linux ARM64 Image (magic "ARM\x64" == 0x644D5241 at offset 0x38)
            if (bytesRead >= 0x40 &&
                buf[0x38] == (byte)'A' && buf[0x39] == (byte)'R' && buf[0x3A] == (byte)'M' && buf[0x3B] == 0x64)
            {
                return new KernelHeaderMetadata(KernelBinaryFormat.LinuxArm64Image, "arm64-v8a", null, null);
            }

            // 3. ELF binary (0x7F 'E' 'L' 'F')
            if (buf[0] == 0x7F && buf[1] == (byte)'E' && buf[2] == (byte)'L' && buf[3] == (byte)'F')
            {
                string? elfArch = null;
                if (bytesRead >= 20)
                {
                    ushort eMachine = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(18, 2));
                    elfArch = eMachine switch
                    {
                        62 => "x86_64",
                        183 => "arm64-v8a",
                        3 => "x86",
                        40 => "armeabi-v7a",
                        _ => null,
                    };
                }
                return new KernelHeaderMetadata(KernelBinaryFormat.ElfKernel, elfArch, null, null);
            }

            // 4. Gzip-compressed kernel image (0x1F 0x8B)
            if (buf[0] == 0x1F && buf[1] == 0x8B)
            {
                return new KernelHeaderMetadata(KernelBinaryFormat.GzipCompressedKernel, null, null, null);
            }

            return new KernelHeaderMetadata(KernelBinaryFormat.Unrecognized, null, null, null);
        }

        /// <summary>
        /// Verifies kernel artifact compatibility, provenance, and optional full SHA-256 integrity
        /// for a specific Android SDK system-image directory (read-only, single-flight cached).
        /// </summary>
        public async Task<KernelImageVerificationReport> VerifySystemImageKernelAsync(
            string systemImageDir,
            KernelVerificationMode mode = KernelVerificationMode.MetadataOnly,
            string? expectedSha256 = null,
            bool isBackgroundOperation = false,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(systemImageDir) || systemImageDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid system image directory path.", nameof(systemImageDir));

            var sw = Stopwatch.StartNew();
            bool lowMemory = IsHostUnderMemoryPressure();

            // Low-resource host policy: defer non-critical background full-integrity hashing under memory pressure
            if (isBackgroundOperation &&
                mode == KernelVerificationMode.FullIntegrity &&
                lowMemory &&
                _storageManager.Policy.DeferBackgroundStorageOnHighMemoryPressure)
            {
                sw.Stop();
                return new KernelImageVerificationReport(
                    SystemImagePath: systemImageDir,
                    KernelArtifactPath: null,
                    KernelArtifactName: null,
                    OverallStaticStatus: KernelVerificationStatus.NotTested,
                    ArtifactAvailabilityStatus: KernelVerificationStatus.NotTested,
                    ArchitectureCompatibilityStatus: KernelVerificationStatus.NotTested,
                    SystemImageCompatibilityStatus: KernelVerificationStatus.NotTested,
                    EmulatorCompatibilityStatus: KernelVerificationStatus.NotTested,
                    IntegrityVerificationStatus: KernelVerificationStatus.NotTested,
                    RuntimeVerificationStatus: KernelVerificationStatus.NotTested,
                    HeaderMetadata: new KernelHeaderMetadata(KernelBinaryFormat.Unknown, null, null, null),
                    Provenance: EmptyProvenance(),
                    KernelLogicalSizeBytes: 0,
                    KernelPhysicalSizeBytes: 0,
                    KernelSha256: null,
                    LowMemoryBackpressureActive: true,
                    BackgroundWorkDeferred: true,
                    Warnings: new[] { "Background full kernel integrity verification deferred due to high host memory pressure." },
                    Errors: Array.Empty<string>(),
                    VerifiedAtUtc: DateTimeOffset.UtcNow,
                    VerificationDurationMs: sw.ElapsedMilliseconds);
            }

            string normalizedDir = Path.GetFullPath(systemImageDir);
            string cacheKey = $"{normalizedDir}|{(int)mode}|{expectedSha256}";

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                string versionKey = BuildVersionKey(normalizedDir, mode, expectedSha256);
                if (!forceRefresh &&
                    _cache.TryGetValue(cacheKey, out var cached) &&
                    string.Equals(cached.VersionKey, versionKey, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return cached.Report;
                }

                Interlocked.Increment(ref _verificationsExecuted);
                var report = await ExecuteVerificationCoreAsync(normalizedDir, mode, expectedSha256, lowMemory, ct).ConfigureAwait(false);

                if (_cache.Count >= MaxCacheEntries)
                    _cache.Clear();
                _cache[cacheKey] = (versionKey, report);
                return report;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        /// <summary>
        /// Verifies all installed Android SDK system images discovered by L2 AndroidSdkDiscoveryService (read-only).
        /// </summary>
        public async Task<IReadOnlyList<KernelImageVerificationReport>> VerifyAllInstalledSystemImagesAsync(
            KernelVerificationMode mode = KernelVerificationMode.MetadataOnly,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var list = new List<KernelImageVerificationReport>(sdkCaps.InstalledSystemImages.Count);
            foreach (var img in sdkCaps.InstalledSystemImages)
            {
                ct.ThrowIfCancellationRequested();
                var rep = await VerifySystemImageKernelAsync(img.InstallPath, mode, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                list.Add(rep);
            }
            return list.AsReadOnly();
        }

        private async Task<KernelImageVerificationReport> ExecuteVerificationCoreAsync(
            string systemImageDir,
            KernelVerificationMode mode,
            string? expectedSha256,
            bool lowMemory,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var warnings = new List<string>();
            var errors = new List<string>();

            if (!Directory.Exists(systemImageDir))
            {
                errors.Add($"System image directory does not exist: '{systemImageDir}'.");
                sw.Stop();
                return new KernelImageVerificationReport(
                    systemImageDir, null, null,
                    OverallStaticStatus: KernelVerificationStatus.Invalid,
                    ArtifactAvailabilityStatus: KernelVerificationStatus.Invalid,
                    ArchitectureCompatibilityStatus: KernelVerificationStatus.Unknown,
                    SystemImageCompatibilityStatus: KernelVerificationStatus.Invalid,
                    EmulatorCompatibilityStatus: KernelVerificationStatus.Unknown,
                    IntegrityVerificationStatus: KernelVerificationStatus.Invalid,
                    RuntimeVerificationStatus: KernelVerificationStatus.NotTested,
                    HeaderMetadata: new KernelHeaderMetadata(KernelBinaryFormat.Unknown, null, null, null),
                    Provenance: EmptyProvenance(),
                    0, 0, null, lowMemory, false,
                    warnings.AsReadOnly(), errors.AsReadOnly(), DateTimeOffset.UtcNow, sw.ElapsedMilliseconds);
            }

            // 1. Parse official SDK provenance (source.properties, package.xml, VerifiedBootParams.textproto)
            var provenance = ReadSystemImageProvenance(systemImageDir, warnings);

            // 2. Locate official kernel artifact (never guess capabilities from filename alone)
            string? kernelPath = FindKernelArtifactPath(systemImageDir);
            string? kernelName = kernelPath is not null ? Path.GetFileName(kernelPath) : null;

            KernelVerificationStatus artifactStatus;
            KernelHeaderMetadata header;
            long logicalBytes = 0, physicalBytes = 0;
            string? computedSha = null;
            KernelVerificationStatus integrityStatus;

            if (kernelPath is null)
            {
                artifactStatus = KernelVerificationStatus.Invalid;
                integrityStatus = KernelVerificationStatus.Invalid;
                header = new KernelHeaderMetadata(KernelBinaryFormat.Unknown, null, null, null);
                errors.Add($"Missing official kernel artifact (expected kernel-ranchu / kernel-ranchu-64) in '{systemImageDir}'.");
            }
            else
            {
                logicalBytes = new FileInfo(kernelPath).Length;
                physicalBytes = SnapshotIntegrityManager.GetPhysicalFileSizeBytes(kernelPath);
                header = InspectKernelHeaderBounded(kernelPath);

                if (logicalBytes == 0)
                {
                    artifactStatus = KernelVerificationStatus.Invalid;
                    integrityStatus = KernelVerificationStatus.Invalid;
                    errors.Add($"Kernel artifact '{kernelName}' is empty (0 bytes) and corrupted.");
                }
                else if (header.Format is KernelBinaryFormat.Unrecognized or KernelBinaryFormat.Unknown)
                {
                    artifactStatus = KernelVerificationStatus.Valid;
                    integrityStatus = KernelVerificationStatus.Invalid;
                    errors.Add($"Kernel artifact '{kernelName}' does not match any supported Linux kernel binary header (bzImage/ARM64/ELF/Gzip).");
                }
                else
                {
                    artifactStatus = KernelVerificationStatus.Valid;
                    if (mode == KernelVerificationMode.FullIntegrity)
                    {
                        computedSha = await _storageManager.ComputeFileSha256Async(kernelPath, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                            !string.Equals(computedSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            integrityStatus = KernelVerificationStatus.Invalid;
                            errors.Add($"Kernel SHA-256 mismatch for '{kernelName}': expected '{expectedSha256}', actual '{computedSha}'.");
                        }
                        else
                        {
                            integrityStatus = KernelVerificationStatus.Valid;
                        }
                    }
                    else
                    {
                        integrityStatus = KernelVerificationStatus.Valid;
                    }
                }
            }

            // 3. System image association (system.img + ramdisk.img + source.properties)
            bool hasSystemImg = File.Exists(Path.Combine(systemImageDir, "system.img"));
            bool hasRamdisk = File.Exists(Path.Combine(systemImageDir, "ramdisk.img"));
            KernelVerificationStatus sysImgStatus;
            if (!hasSystemImg)
            {
                sysImgStatus = KernelVerificationStatus.Invalid;
                errors.Add($"Associated 'system.img' is missing in '{systemImageDir}'.");
            }
            else if (!hasRamdisk)
            {
                sysImgStatus = KernelVerificationStatus.Invalid;
                errors.Add($"Associated 'ramdisk.img' is missing in '{systemImageDir}'.");
            }
            else if (!provenance.HasSourceProperties)
            {
                sysImgStatus = KernelVerificationStatus.Unknown;
                warnings.Add("Missing official 'source.properties'; API level and emulator dependency provenance cannot be verified.");
            }
            else
            {
                sysImgStatus = KernelVerificationStatus.Valid;
            }

            // 4. Architecture compatibility (compare verified binary header & declared ABI against host capabilities)
            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            KernelVerificationStatus archStatus = EvaluateArchitectureCompatibility(header, provenance, sdkCaps, errors, warnings);

            // 5. Official Emulator version compatibility (compare installed EmulatorVersion vs Pkg.Dependencies=emulator#X.Y.Z)
            KernelVerificationStatus emuStatus = EvaluateEmulatorCompatibility(provenance, sdkCaps, errors, warnings);

            // 6. Runtime verification is ALWAYS NotTested during static inspection (never claim runtime compatibility from static files)
            const KernelVerificationStatus runtimeStatus = KernelVerificationStatus.NotTested;

            // 7. Compute overall static status
            KernelVerificationStatus overall;
            if (artifactStatus == KernelVerificationStatus.Invalid ||
                integrityStatus == KernelVerificationStatus.Invalid ||
                sysImgStatus == KernelVerificationStatus.Invalid)
            {
                overall = KernelVerificationStatus.Invalid;
            }
            else if (archStatus == KernelVerificationStatus.Unsupported || emuStatus == KernelVerificationStatus.Unsupported)
            {
                overall = KernelVerificationStatus.Unsupported;
            }
            else if (archStatus == KernelVerificationStatus.Unknown ||
                     emuStatus == KernelVerificationStatus.Unknown ||
                     sysImgStatus == KernelVerificationStatus.Unknown)
            {
                overall = KernelVerificationStatus.Unknown;
            }
            else
            {
                overall = KernelVerificationStatus.Valid;
            }

            sw.Stop();
            return new KernelImageVerificationReport(
                SystemImagePath: systemImageDir,
                KernelArtifactPath: kernelPath,
                KernelArtifactName: kernelName,
                OverallStaticStatus: overall,
                ArtifactAvailabilityStatus: artifactStatus,
                ArchitectureCompatibilityStatus: archStatus,
                SystemImageCompatibilityStatus: sysImgStatus,
                EmulatorCompatibilityStatus: emuStatus,
                IntegrityVerificationStatus: integrityStatus,
                RuntimeVerificationStatus: runtimeStatus,
                HeaderMetadata: header,
                Provenance: provenance,
                KernelLogicalSizeBytes: logicalBytes,
                KernelPhysicalSizeBytes: physicalBytes,
                KernelSha256: computedSha,
                LowMemoryBackpressureActive: lowMemory,
                BackgroundWorkDeferred: false,
                Warnings: warnings.AsReadOnly(),
                Errors: errors.AsReadOnly(),
                VerifiedAtUtc: DateTimeOffset.UtcNow,
                VerificationDurationMs: sw.ElapsedMilliseconds);
        }

        private static SystemImageProvenance ReadSystemImageProvenance(string dir, List<string> warnings)
        {
            string spPath = Path.Combine(dir, "source.properties");
            bool hasSp = File.Exists(spPath);
            bool hasPkgXml = File.Exists(Path.Combine(dir, "package.xml"));
            bool hasVbParams = File.Exists(Path.Combine(dir, "VerifiedBootParams.textproto"));

            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (hasSp)
            {
                var parsed = AvdConfigurationService.ParseIniFileSafe(spPath);
                foreach (var kv in parsed.Values)
                    props[kv.Key] = kv.Value;
            }

            props.TryGetValue("Addon.VendorDisplay", out string? vendor);
            props.TryGetValue("Pkg.Revision", out string? revision);
            props.TryGetValue("AndroidVersion.ApiLevel", out string? apiLevel);
            props.TryGetValue("SystemImage.Abi", out string? abi);
            props.TryGetValue("SystemImage.TagId", out string? tagId);

            string? reqEmu = null;
            if (props.TryGetValue("Pkg.Dependencies", out string? deps) && !string.IsNullOrWhiteSpace(deps))
            {
                foreach (var token in deps.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.StartsWith("emulator#", StringComparison.OrdinalIgnoreCase))
                        reqEmu = token["emulator#".Length..].Trim();
                }
            }

            // Read-only factual observation of auxiliary non-stock files (e.g. .avd-ksu.json, ramdisk.img.stock)
            var auxFiles = new List<string>();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file);
                    if (name.EndsWith(".stock", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith(".avd-", StringComparison.OrdinalIgnoreCase))
                    {
                        auxFiles.Add(name);
                    }
                }
            }
            catch { }

            if (auxFiles.Count > 0)
            {
                warnings.Add($"Non-stock auxiliary files observed in system image directory: {string.Join(", ", auxFiles)} (image may differ from clean stock SDK distribution).");
            }

            return new SystemImageProvenance(
                HasSourceProperties: hasSp,
                HasPackageXml: hasPkgXml,
                HasVerifiedBootParams: hasVbParams,
                VendorDisplay: vendor,
                PackageRevision: revision,
                RequiredEmulatorVersion: reqEmu,
                DeclaredApiLevel: apiLevel,
                DeclaredAbi: abi,
                DeclaredTagId: tagId,
                HasNonStockAuxiliaryFiles: auxFiles.Count > 0,
                NonStockAuxiliaryFiles: auxFiles.AsReadOnly());
        }

        private static KernelVerificationStatus EvaluateArchitectureCompatibility(
            KernelHeaderMetadata header,
            SystemImageProvenance prov,
            VirtualizationEngineCapabilities sdkCaps,
            List<string> errors,
            List<string> warnings)
        {
            if (sdkCaps.ArchitectureState == CapabilityState.Unsupported)
                return KernelVerificationStatus.Unsupported;

            string? effectiveArch = header.DetectedBinaryArchitecture ?? prov.DeclaredAbi;
            if (string.IsNullOrWhiteSpace(effectiveArch))
            {
                warnings.Add("Kernel binary architecture could not be verified from header or source.properties.");
                return KernelVerificationStatus.Unknown;
            }

            if (!string.IsNullOrWhiteSpace(header.DetectedBinaryArchitecture) &&
                !string.IsNullOrWhiteSpace(prov.DeclaredAbi) &&
                !string.Equals(header.DetectedBinaryArchitecture, prov.DeclaredAbi, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Architecture mismatch: kernel header indicates '{header.DetectedBinaryArchitecture}', but source.properties declares '{prov.DeclaredAbi}'.");
                return KernelVerificationStatus.Invalid;
            }

            bool supported = sdkCaps.SupportedGuestAbis.Any(a =>
                string.Equals(a, effectiveArch, StringComparison.OrdinalIgnoreCase));
            if (!supported)
            {
                errors.Add($"Kernel architecture '{effectiveArch}' is unsupported on host architecture '{sdkCaps.HostArchitecture}'.");
                return KernelVerificationStatus.Unsupported;
            }

            return KernelVerificationStatus.Valid;
        }

        private static KernelVerificationStatus EvaluateEmulatorCompatibility(
            SystemImageProvenance prov,
            VirtualizationEngineCapabilities sdkCaps,
            List<string> errors,
            List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(prov.RequiredEmulatorVersion))
                return KernelVerificationStatus.Unknown;

            if (string.IsNullOrWhiteSpace(sdkCaps.EmulatorVersion))
            {
                warnings.Add($"System image requires emulator >= {prov.RequiredEmulatorVersion}, but installed emulator version is unknown.");
                return KernelVerificationStatus.Unknown;
            }

            if (TryParseComparableVersion(sdkCaps.EmulatorVersion, out var installed) &&
                TryParseComparableVersion(prov.RequiredEmulatorVersion, out var required))
            {
                if (installed < required)
                {
                    errors.Add($"Installed Android Emulator ({installed}) is older than required by system image ({required}).");
                    return KernelVerificationStatus.Unsupported;
                }
                return KernelVerificationStatus.Valid;
            }

            warnings.Add($"Could not compare emulator versions ('{sdkCaps.EmulatorVersion}' vs required '{prov.RequiredEmulatorVersion}').");
            return KernelVerificationStatus.Unknown;
        }

        private static bool TryParseComparableVersion(string raw, out Version version)
        {
            string cleaned = raw.Trim().Split(' ')[0];
            return Version.TryParse(cleaned, out version!);
        }

        private static string? FindKernelArtifactPath(string systemImageDir)
        {
            foreach (var name in OfficialKernelArtifactCandidates)
            {
                string candidate = Path.Combine(systemImageDir, name);
                if (File.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        private static string? ReadNullTerminatedAscii(byte[] buffer, int startOffset, int maxLen)
        {
            int end = startOffset;
            int limit = Math.Min(buffer.Length, startOffset + maxLen);
            while (end < limit && buffer[end] != 0)
            {
                if (buffer[end] < 0x20 || buffer[end] > 0x7E)
                    break;
                end++;
            }
            return end > startOffset ? Encoding.ASCII.GetString(buffer, startOffset, end - startOffset).Trim() : null;
        }

        private static string BuildVersionKey(string dir, KernelVerificationMode mode, string? expectedSha)
        {
            string? kPath = FindKernelArtifactPath(dir);
            long kTicks = kPath is not null && File.Exists(kPath) ? File.GetLastWriteTimeUtc(kPath).Ticks : 0;
            long kLen = kPath is not null && File.Exists(kPath) ? new FileInfo(kPath).Length : 0;
            string sp = Path.Combine(dir, "source.properties");
            long spTicks = File.Exists(sp) ? File.GetLastWriteTimeUtc(sp).Ticks : 0;
            return $"{(int)mode}|{kTicks}|{kLen}|{spTicks}|{expectedSha}";
        }

        private bool IsHostUnderMemoryPressure()
        {
            if (_hostController is null) return false;
            var snap = _hostController.GetStatusSnapshot();
            if (snap.LastResourceAdmission is null) return false;
            return snap.LastResourceAdmission.Admission == AdmissionDecision.Rejected ||
                   snap.LastResourceAdmission.MemoryPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;
        }

        private static SystemImageProvenance EmptyProvenance()
            => new(false, false, false, null, null, null, null, null, null, false, Array.Empty<string>());

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
        }
    }
}

