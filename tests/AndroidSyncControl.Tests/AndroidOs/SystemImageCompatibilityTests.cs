using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Host-side unit, dependency-graph incremental cache, low-memory backpressure,
    /// and read-only real-SDK verification tests for L4.2 SystemImageCompatibilityService.
    /// Strictly read-only on system images; never fabricates live Guest runtime verification.
    /// </summary>
    public sealed class SystemImageCompatibilityTests
    {
        private readonly ITestOutputHelper _output;

        public SystemImageCompatibilityTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static string CreateSyntheticSystemImage(
            string rootDir,
            string api = "33",
            string buildPropApi = "33",
            string sourceAbi = "x86_64",
            string buildPropAbi = "x86_64",
            string? abiList = null,
            string? nativeBridge = null,
            bool trebleEnabled = true,
            bool includeVendorImg = true,
            bool addNonStockFile = false)
        {
            Directory.CreateDirectory(rootDir);

            // source.properties
            File.WriteAllText(Path.Combine(rootDir, "source.properties"),
                $"Pkg.Desc=Android SDK System Image\n" +
                $"Pkg.Revision=12\n" +
                $"AndroidVersion.ApiLevel={api}\n" +
                $"SystemImage.Abi={sourceAbi}\n" +
                $"SystemImage.TagId=google_apis\n" +
                $"Addon.VendorDisplay=Google Inc.\n");

            // package.xml
            File.WriteAllText(Path.Combine(rootDir, "package.xml"), "<ns2:repository><localPackage path=\"system-images;android-33;google_apis;x86_64\"/></ns2:repository>");

            // VerifiedBootParams.textproto
            File.WriteAllText(Path.Combine(rootDir, "VerifiedBootParams.textproto"),
                "major_version: 2\nparam: \"androidboot.vbmeta.hash_alg=sha256\"\nparam: \"androidboot.vbmeta.digest=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\"\n");

            // advancedFeatures.ini
            File.WriteAllText(Path.Combine(rootDir, "advancedFeatures.ini"),
                "DynamicPartition = on\nVirtioInput = on\nVirtioWifi = on\nVirtioSndCard = on\n");

            // build.prop
            var bp = new StringBuilder();
            bp.AppendLine($"ro.build.version.sdk={buildPropApi}");
            bp.AppendLine($"ro.system.build.version.sdk={buildPropApi}");
            bp.AppendLine($"ro.build.version.release={(buildPropApi == "34" ? "14" : "13")}");
            bp.AppendLine("ro.build.version.security_patch=2024-03-01");
            bp.AppendLine("ro.build.id=TE1A.240213.009");
            bp.AppendLine("ro.build.type=userdebug");
            bp.AppendLine("ro.build.tags=dev-keys");
            bp.AppendLine($"ro.product.cpu.abi={buildPropAbi}");
            bp.AppendLine($"ro.system.product.cpu.abilist={abiList ?? buildPropAbi}");
            bp.AppendLine($"ro.treble.enabled={(trebleEnabled ? "true" : "false")}");
            bp.AppendLine("ro.secure=1");
            bp.AppendLine("ro.debuggable=1");
            if (!string.IsNullOrWhiteSpace(nativeBridge))
                bp.AppendLine($"ro.dalvik.vm.native.bridge={nativeBridge}");
            File.WriteAllText(Path.Combine(rootDir, "build.prop"), bp.ToString());

            // Valid Linux x86_64 bzImage header (HdrS + protocol 2.15 + GKI version string)
            byte[] bz = new byte[4096];
            bz[0x1FE] = 0x55; bz[0x1FF] = 0xAA;
            bz[0x202] = (byte)'H'; bz[0x203] = (byte)'d'; bz[0x204] = (byte)'r'; bz[0x205] = (byte)'S';
            BinaryPrimitives.WriteUInt16LittleEndian(bz.AsSpan(0x206, 2), 0x020F); // protocol 2.15
            BinaryPrimitives.WriteUInt16LittleEndian(bz.AsSpan(0x20E, 2), 0x0400); // version at 0x600
            BinaryPrimitives.WriteUInt16LittleEndian(bz.AsSpan(0x236, 2), 0x0001); // XLF_KERNEL_64
            string kver = api == "34"
                ? "6.1.23-android14-4-00265-g123456 (android-build@ab)"
                : "5.15.119-android13-8-00012-gabcdef (android-build@ab)";
            Encoding.ASCII.GetBytes(kver).CopyTo(bz, 0x600);
            File.WriteAllBytes(Path.Combine(rootDir, "kernel-ranchu"), bz);

            // GPT dynamic partition image helper (EFI PART at offset 512)
            byte[] gpt = new byte[4096];
            Encoding.ASCII.GetBytes("EFI PART").CopyTo(gpt, 512);
            File.WriteAllBytes(Path.Combine(rootDir, "system.img"), gpt);
            if (includeVendorImg)
                File.WriteAllBytes(Path.Combine(rootDir, "vendor.img"), gpt);

            // LZ4 ramdisk archive (magic 0x04 0x22 0x4D 0x18)
            byte[] lz4 = new byte[512];
            lz4[0] = 0x04; lz4[1] = 0x22; lz4[2] = 0x4D; lz4[3] = 0x18;
            File.WriteAllBytes(Path.Combine(rootDir, "ramdisk.img"), lz4);

            // Zero-initialized userdata template
            File.WriteAllBytes(Path.Combine(rootDir, "userdata.img"), new byte[4096]);

            if (addNonStockFile)
                File.WriteAllBytes(Path.Combine(rootDir, "ramdisk.img.stock"), lz4);

            return rootDir;
        }

        private static (SystemImageCompatibilityService Service, IDisposable Cleanup) CreateServiceStack(string tempRoot, HostInfrastructureController? hostCtrl = null)
        {
            string sdkDir = Path.Combine(tempRoot, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            var storage = new SnapshotIntegrityManager(new StoragePolicyConfig());
            var hv = new HypervisorCapabilityService();
            var sdk = new AndroidSdkDiscoveryService(
                new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir },
                hv,
                hostCtrl);
            var kernel = new KernelImageVerificationService(storage, sdk, hostCtrl);
            var drv = new DeviceDriverCompatibilityService(kernel, sdk, null, hostCtrl);
            var fs = new GuestFilesystemCompatibilityService(storage, drv, sdk, hostCtrl);
            var svc = new SystemImageCompatibilityService(sdk, kernel, drv, fs, hostCtrl);

            return (svc, new CompositeDisposable(svc, fs, drv, kernel, sdk));
        }

        private sealed class CompositeDisposable : IDisposable
        {
            private readonly IDisposable[] _items;
            public CompositeDisposable(params IDisposable[] items) => _items = items;
            public void Dispose()
            {
                foreach (var d in _items)
                {
                    try { d.Dispose(); } catch { }
                }
            }
        }

        [Fact]
        public async Task SystemImage_CleanOfficialTrebleImage_PassesStaticAndKeepsRuntimeNotTested()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_sysimg_clean_{Guid.NewGuid():N}");
            try
            {
                string imgDir = CreateSyntheticSystemImage(Path.Combine(temp, "sysimg_33"));
                var (svc, cleanup) = CreateServiceStack(temp);
                using (cleanup)
                {
                    var rep = await svc.EvaluateSystemImageAsync(imgDir);

                    Assert.Equal(SystemImageCompatibilityStatus.CompatibleStatic, rep.OverallStaticStatus);
                    Assert.Equal(DeviceCapabilityState.NotTested, rep.RuntimeVerificationState);
                    Assert.Equal(ImageProvenanceStatus.VerifiedOfficialImage, rep.ImageProvenance);
                    Assert.True(rep.IsApprovedCleanBaseline);
                    Assert.Equal(33, rep.OsMetadata.SdkApiLevel);
                    Assert.Equal("x86_64", rep.OsMetadata.PrimaryAbi);
                    Assert.True(rep.OsMetadata.TrebleEnabled);
                    Assert.True(rep.OsMetadata.DynamicPartitionEnabled);
                    Assert.Equal(4, rep.NodeEvaluations.Count);
                    Assert.All(rep.NodeEvaluations, n => Assert.Equal(SystemImageCompatibilityStatus.CompatibleStatic, n.Status));
                    Assert.Empty(rep.Errors);
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task SystemImage_ApiMismatchBetweenSourcePropertiesAndBuildProp_ReturnsIncompatible()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_sysimg_apimismatch_{Guid.NewGuid():N}");
            try
            {
                string imgDir = CreateSyntheticSystemImage(Path.Combine(temp, "sysimg_badapi"), api: "33", buildPropApi: "34");
                var (svc, cleanup) = CreateServiceStack(temp);
                using (cleanup)
                {
                    var rep = await svc.EvaluateSystemImageAsync(imgDir);

                    Assert.Equal(SystemImageCompatibilityStatus.Incompatible, rep.OverallStaticStatus);
                    Assert.False(rep.IsApprovedCleanBaseline);
                    var metaNode = rep.NodeEvaluations.Single(n => n.NodeId == SystemImageNodeId.OsMetadata);
                    Assert.Equal(SystemImageCompatibilityStatus.Incompatible, metaNode.Status);
                    Assert.Contains(rep.Errors, e => e.Contains("API level mismatch", StringComparison.OrdinalIgnoreCase));
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task SystemImage_AbiMismatchAndNativeBridgeAbiList_HandledAccurately()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_sysimg_abi_{Guid.NewGuid():N}");
            try
            {
                // Case A: Genuine mismatch (arm64-v8a build.prop on x86_64 kernel)
                string badDir = CreateSyntheticSystemImage(
                    Path.Combine(temp, "sysimg_badabi"),
                    sourceAbi: "arm64-v8a",
                    buildPropAbi: "arm64-v8a");

                // Case B: Official API 34 x86_64 image with libndk_translation secondary arm64-v8a ABI
                string bridgeDir = CreateSyntheticSystemImage(
                    Path.Combine(temp, "sysimg_bridge34"),
                    api: "34",
                    buildPropApi: "34",
                    sourceAbi: "x86_64",
                    buildPropAbi: "x86_64",
                    abiList: "x86_64,arm64-v8a",
                    nativeBridge: "libndk_translation.so");

                var (svc, cleanup) = CreateServiceStack(temp);
                using (cleanup)
                {
                    var badRep = await svc.EvaluateSystemImageAsync(badDir);
                    Assert.Equal(SystemImageCompatibilityStatus.Incompatible, badRep.OverallStaticStatus);
                    Assert.Contains(badRep.Errors, e => e.Contains("Architecture mismatch", StringComparison.OrdinalIgnoreCase));

                    var bridgeRep = await svc.EvaluateSystemImageAsync(bridgeDir);
                    Assert.Equal(SystemImageCompatibilityStatus.CompatibleStatic, bridgeRep.OverallStaticStatus);
                    Assert.Equal("libndk_translation.so", bridgeRep.OsMetadata.NativeBridgeLibrary);
                    Assert.Equal(2, bridgeRep.OsMetadata.SupportedAbis.Count);
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task SystemImage_MissingRequiredTrebleVendorPartition_ReturnsIncompatible()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_sysimg_novendor_{Guid.NewGuid():N}");
            try
            {
                string imgDir = CreateSyntheticSystemImage(Path.Combine(temp, "sysimg_novendor"), trebleEnabled: true, includeVendorImg: false);
                var (svc, cleanup) = CreateServiceStack(temp);
                using (cleanup)
                {
                    var rep = await svc.EvaluateSystemImageAsync(imgDir);

                    Assert.Equal(SystemImageCompatibilityStatus.Incompatible, rep.OverallStaticStatus);
                    var partNode = rep.NodeEvaluations.Single(n => n.NodeId == SystemImageNodeId.PartitionLayout);
                    Assert.Equal(SystemImageCompatibilityStatus.Incompatible, partNode.Status);
                    var vendorCheck = rep.PartitionChecks.Single(p => p.Role == PartitionRole.Vendor);
                    Assert.True(vendorCheck.Required);
                    Assert.False(vendorCheck.Present);
                    Assert.False(vendorCheck.Compatible);
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task SystemImage_ModifiedProvenance_ReturnsDegradedAndExcludedFromCleanBaseline()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_sysimg_prov_{Guid.NewGuid():N}");
            try
            {
                string imgDir = CreateSyntheticSystemImage(Path.Combine(temp, "sysimg_mod"), addNonStockFile: true);
                var (svc, cleanup) = CreateServiceStack(temp);
                using (cleanup)
                {
                    var rep = await svc.EvaluateSystemImageAsync(imgDir);

                    Assert.Equal(SystemImageCompatibilityStatus.DegradedProvenance, rep.OverallStaticStatus);
                    Assert.Equal(ImageProvenanceStatus.ModifiedOrUnknownProvenance, rep.ImageProvenance);
                    Assert.False(rep.IsApprovedCleanBaseline);
                    Assert.Contains(rep.Warnings, w => w.Contains("ramdisk.img.stock", StringComparison.OrdinalIgnoreCase));
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task SystemImage_DependencyAwareIncrementalCache_RecomputesOnlyAffectedNodesAndHandlesConcurrency()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_sysimg_inc_{Guid.NewGuid():N}");
            try
            {
                string imgDir = CreateSyntheticSystemImage(Path.Combine(temp, "sysimg_inc"));
                var (svc, cleanup) = CreateServiceStack(temp);
                using (cleanup)
                {
                    // 1. Cold run: all 4 DAG nodes computed
                    var cold = await svc.EvaluateSystemImageAsync(imgDir);
                    Assert.Equal(4, cold.RecomputedNodes.Count);
                    Assert.Empty(cold.ReusedNodes);
                    Assert.Equal(1, svc.EvaluationsExecuted);

                    // 2. Concurrent warm cache hits (24 tasks) -> zero recomputation
                    var tasks = Enumerable.Range(0, 24).Select(_ => svc.EvaluateSystemImageAsync(imgDir)).ToArray();
                    var warmResults = await Task.WhenAll(tasks);
                    Assert.All(warmResults, r =>
                    {
                        Assert.Empty(r.RecomputedNodes);
                        Assert.Equal(4, r.ReusedNodes.Count);
                    });
                    Assert.Equal(1, svc.EvaluationsExecuted);
                    Assert.True(svc.CacheHits >= 24);

                    // 3. Touch ONLY system.img timestamp -> PartitionLayout & ProvenanceAndReadiness recompute,
                    //    while independent OsMetadata & ArchitectureAndKernelAlignment are REUSED from cache!
                    string sysImgPath = Path.Combine(imgDir, "system.img");
                    File.SetLastWriteTimeUtc(sysImgPath, File.GetLastWriteTimeUtc(sysImgPath).AddSeconds(5));

                    var inc = await svc.EvaluateSystemImageAsync(imgDir);
                    Assert.Equal(2, svc.EvaluationsExecuted);
                    Assert.Contains(SystemImageNodeId.PartitionLayout, inc.RecomputedNodes);
                    Assert.Contains(SystemImageNodeId.ProvenanceAndReadiness, inc.RecomputedNodes);
                    Assert.Contains(SystemImageNodeId.OsMetadata, inc.ReusedNodes);
                    Assert.Contains(SystemImageNodeId.ArchitectureAndKernelAlignment, inc.ReusedNodes);
                    Assert.True(svc.IncrementalNodeReuses >= 2);
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task SystemImage_LowMemoryBackpressure_DefersBackgroundWorkAndRespectsCancellation()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_sysimg_lowmem_{Guid.NewGuid():N}");
            try
            {
                string imgDir = CreateSyntheticSystemImage(Path.Combine(temp, "sysimg_lm"));
                string cfgPath = Path.Combine(temp, "host-cfg.json");
                string storeDir = Path.Combine(temp, "storage");
                Directory.CreateDirectory(storeDir);

                var lowMemSnap = new HostHardwareSnapshot(
                    OsVersion: "Windows 11",
                    CpuArchitecture: "X64",
                    LogicalCores: 8,
                    TotalMemoryBytes: 8L * 1024 * 1024 * 1024,
                    AvailableMemoryBytes: 400L * 1024 * 1024,
                    GpuAdapters: Array.Empty<HostGpuAdapter>(),
                    SystemDrive: new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024, true),
                    CapturedAt: DateTimeOffset.UtcNow,
                    Memory: new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 400L * 1024 * 1024, 95),
                    Cpu: new HostCpuInfo("X64", 4, 8, true));

                using var ctrl = new HostInfrastructureController(
                    cfgPath,
                    storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowMemSnap),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(
                        HypervisorBackend.None, false, false, false, "None")));
                await ctrl.InitializeAsync();

                var deferred = await ctrl.SystemImageValidator.EvaluateSystemImageAsync(imgDir, isBackgroundOperation: true);
                Assert.True(deferred.LowMemoryBackpressureActive);
                Assert.True(deferred.BackgroundWorkDeferred);
                Assert.Equal(SystemImageCompatibilityStatus.NotTested, deferred.OverallStaticStatus);

                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    ctrl.SystemImageValidator.EvaluateSystemImageAsync(imgDir, ct: cts.Token));
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task SystemImage_LiveReadOnlyRealSdkAndControllerIntegrationBenchmark()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_sysimg_live_{Guid.NewGuid():N}");
            try
            {
                string cfgPath = Path.Combine(temp, "host-cfg.json");
                string storeDir = Path.Combine(temp, "storage");
                Directory.CreateDirectory(storeDir);

                using var ctrl = new HostInfrastructureController(cfgPath, storeDir);
                await ctrl.InitializeAsync();

                var sdkCaps = await ctrl.SdkDiscovery.DiscoverAsync();
                if (sdkCaps.SdkState != CapabilityState.Available || sdkCaps.InstalledSystemImages.Count == 0)
                {
                    _output.WriteLine("[L4-002 LIVE] No local Android SDK system images discovered in current environment; skipping live SDK benchmark.");
                    return;
                }

                // Cold read-only evaluation of all installed real SDK system images
                long allocBeforeCold = GC.GetTotalAllocatedBytes(precise: true);
                var swCold = Stopwatch.StartNew();
                var coldReports = await ctrl.SystemImageValidator.EvaluateAllInstalledSystemImagesAsync(forceRefresh: true);
                swCold.Stop();
                long allocCold = GC.GetTotalAllocatedBytes(precise: true) - allocBeforeCold;

                // Warm cached hit benchmark (100 iterations)
                long allocBeforeCached = GC.GetTotalAllocatedBytes(precise: true);
                var swCached = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++)
                {
                    var cached = await ctrl.SystemImageValidator.EvaluateSystemImageAsync(coldReports[0].SystemImagePath);
                    Assert.Empty(cached.RecomputedNodes);
                    Assert.Equal(4, cached.ReusedNodes.Count);
                }
                swCached.Stop();
                long allocCachedPerCall = (GC.GetTotalAllocatedBytes(precise: true) - allocBeforeCached) / 100;
                double cachedMsPerCall = swCached.Elapsed.TotalMilliseconds / 100.0;

                Assert.NotEmpty(coldReports);
                foreach (var r in coldReports)
                {
                    Assert.Equal(DeviceCapabilityState.NotTested, r.RuntimeVerificationState);
                    Assert.Equal(4, r.NodeEvaluations.Count);
                    Assert.True(r.OsMetadata.BuildPropExists);
                    _output.WriteLine(
                        $"[L4-002 LIVE] {Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(r.SystemImagePath)))}/{Path.GetFileName(r.SystemImagePath)}: " +
                        $"Status={r.OverallStaticStatus}, CleanBaseline={r.IsApprovedCleanBaseline}, Provenance={r.ImageProvenance}, " +
                        $"API={r.OsMetadata.SdkApiLevel}, PrimaryABI={r.OsMetadata.PrimaryAbi}, Treble={r.OsMetadata.TrebleEnabled}, " +
                        $"DynPart={r.OsMetadata.DynamicPartitionEnabled}, Runtime={r.RuntimeVerificationState}, Duration={r.VerificationDurationMs}ms");
                }

                // Verify RuntimeDiagnosticService integration exposes L4 SystemImageCompatibilityReadiness
                var diag = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync();
                Assert.NotEqual(ReadinessState.Ready, diag.SystemImageCompatibilityReadiness); // Live Guest still NotTested/Degraded

                _output.WriteLine(
                    $"[L4-002 BENCHMARK] Images={coldReports.Count} | ColdTotal={swCold.Elapsed.TotalMilliseconds:F2} ms (Alloc={allocCold:N0} B) | " +
                    $"CachedHit={cachedMsPerCall:F4} ms/call (Alloc={allocCachedPerCall:N0} B/call) | DiagAxis={diag.SystemImageCompatibilityReadiness}");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}
