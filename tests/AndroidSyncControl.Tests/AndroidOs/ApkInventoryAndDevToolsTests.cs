using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.AndroidOs.Diagnostics;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Full 15-scenario verification matrix + live read-only workspace scan &amp; cold/warm benchmark
    /// for L4-003B APK Inventory Engine &amp; ProxyPin Development Tool Discovery.
    /// Strictly read-only on apks/ and tools/proxypin/; never modifies APKs or launches external GUI binaries.
    /// </summary>
    [Collection("PerformanceBenchmarks")]
    public sealed class ApkInventoryAndDevToolsTests
    {
        private readonly ITestOutputHelper _output;

        public ApkInventoryAndDevToolsTests(ITestOutputHelper output) => _output = output;

        private static string CreateZipArchive(string path, params (string EntryName, string Content)[] entries)
        {
            if (File.Exists(path)) File.Delete(path);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var (name, content) in entries)
            {
                var e = zip.CreateEntry(name);
                using var w = new StreamWriter(e.Open());
                w.Write(content);
            }
            return path;
        }

        private static byte[] CreateMinimalValidPeHeader()
        {
            byte[] pe = new byte[256];
            pe[0] = (byte)'M'; pe[1] = (byte)'Z';
            BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), 0x80);
            pe[0x80] = (byte)'P'; pe[0x81] = (byte)'E'; pe[0x82] = 0; pe[0x83] = 0;
            return pe;
        }

        private static SystemImageCompatibilityReport MakeTargetImage(int api, string primaryAbi, string[] supportedAbis, string? nativeBridge = null)
            => new(
                SystemImagePath: $"C:\\SyntheticSdk\\system-images\\android-{api}\\{primaryAbi}",
                OverallStaticStatus: SystemImageCompatibilityStatus.CompatibleStatic,
                RuntimeVerificationState: DeviceCapabilityState.NotTested,
                ImageProvenance: ImageProvenanceStatus.VerifiedOfficialImage,
                IsApprovedCleanBaseline: true,
                OsMetadata: new AndroidOsBuildMetadata(
                    true, false, api, api, api.ToString(), "2024-03-01", "ID", "userdebug", "dev-keys", "flavor", "fp",
                    primaryAbi, supportedAbis, nativeBridge, true, null, null, 24, "1", "1", true,
                    new Dictionary<string, string>()),
                PartitionChecks: Array.Empty<PartitionDependencyCheck>(),
                NodeEvaluations: Array.Empty<SystemImageNodeEvaluation>(),
                Evidence: Array.Empty<SystemImageEvidenceItem>(),
                RecomputedNodes: Array.Empty<SystemImageNodeId>(),
                ReusedNodes: Array.Empty<SystemImageNodeId>(),
                LowMemoryBackpressureActive: false,
                BackgroundWorkDeferred: false,
                Warnings: Array.Empty<string>(),
                Errors: Array.Empty<string>(),
                VerifiedAtUtc: DateTimeOffset.UtcNow,
                VerificationDurationMs: 1);

        [Fact]
        public async Task ApkInventory_MissingEmptyInvalidCorrupted_AndSplitDependencies()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_003b_apk_{Guid.NewGuid():N}");
            try
            {
                using var svc = new ApkInventoryService();

                // 1. Missing directory
                var missingRep = await svc.ScanDirectoryAsync(Path.Combine(temp, "does_not_exist"));
                Assert.False(missingRep.DirectoryExists);
                Assert.Empty(missingRep.Packages);

                // 2. Empty directory
                string emptyDir = Path.Combine(temp, "empty");
                Directory.CreateDirectory(emptyDir);
                var emptyRep = await svc.ScanDirectoryAsync(emptyDir);
                Assert.True(emptyRep.DirectoryExists);
                Assert.Equal(0, emptyRep.TotalFilesScanned);

                // 3, 4, 8: Invalid APK, Corrupted APK, Missing split dependency (.xapk & .apks)
                string badDir = Path.Combine(temp, "bad_apks");
                Directory.CreateDirectory(badDir);
                CreateZipArchive(Path.Combine(badDir, "not_an_apk.apk"), ("hello.txt", "no manifest"));
                File.WriteAllBytes(Path.Combine(badDir, "corrupted.apk"), new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00 });
                File.WriteAllBytes(Path.Combine(badDir, "empty_zero.apk"), Array.Empty<byte>());
                CreateZipArchive(Path.Combine(badDir, "missing_split.xapk"),
                    ("manifest.json", """{"package_name":"com.androidsynccontrol.qa.split","version_name":"1.0","version_code":1,"min_sdk_version":24,"split_apks":[{"file":"base.apk"},{"file":"split_config.arm64_v8a.apk"}]}"""),
                    ("base.apk", "stub"));
                CreateZipArchive(Path.Combine(badDir, "no_base.apks"),
                    ("split_config.arm64_v8a.apk", "stub"));

                var targetApi33 = MakeTargetImage(33, "x86_64", new[] { "x86_64" });
                var badRep = await svc.ScanDirectoryAsync(badDir, targetSystemImage: targetApi33);
                Assert.Equal(5, badRep.TotalFilesScanned);

                var notApk = badRep.Packages.Single(p => p.FileName == "not_an_apk.apk");
                Assert.Equal(ApkIntegrityStatus.InvalidFormat, notApk.IntegrityStatus);

                var corrupt = badRep.Packages.Single(p => p.FileName == "corrupted.apk");
                Assert.Equal(ApkIntegrityStatus.CorruptedArchive, corrupt.IntegrityStatus);

                var zero = badRep.Packages.Single(p => p.FileName == "empty_zero.apk");
                Assert.Equal(ApkIntegrityStatus.CorruptedArchive, zero.IntegrityStatus);

                var missSplit = badRep.CompatibilityAssessments.Single(a => a.Package.FileName == "missing_split.xapk");
                Assert.Equal(ApkSplitDependencyStatus.MissingDeclaredSplit, missSplit.Package.SplitStatus);
                Assert.Equal(ApkCompatibilityStatus.MissingSplitDependency, missSplit.Status);

                var noBase = badRep.CompatibilityAssessments.Single(a => a.Package.FileName == "no_base.apks");
                Assert.Equal(ApkSplitDependencyStatus.MissingBaseApk, noBase.Package.SplitStatus);
                Assert.Equal(ApkCompatibilityStatus.MissingSplitDependency, noBase.Status);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task ApkInventory_DuplicatePackage_MultipleVersions_UnsupportedAbi_AndNativeBridge()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_003b_abi_{Guid.NewGuid():N}");
            try
            {
                string dir = Path.Combine(temp, "pkgs");
                Directory.CreateDirectory(dir);

                // Two versions of same project-owned QA package (x86_64)
                CreateZipArchive(Path.Combine(dir, "qa_demo_v1.xapk"),
                    ("manifest.json", """{"package_name":"com.androidsynccontrol.qa.demo","version_name":"1.0.0","version_code":1,"min_sdk_version":24,"target_sdk_version":34,"split_apks":[{"file":"base.apk"},{"file":"split_config.x86_64.apk"}]}"""),
                    ("base.apk", "stub"), ("split_config.x86_64.apk", "stub"));
                CreateZipArchive(Path.Combine(dir, "qa_demo_v2.xapk"),
                    ("manifest.json", """{"package_name":"com.androidsynccontrol.qa.demo","version_name":"2.0.0","version_code":2,"min_sdk_version":26,"target_sdk_version":34,"split_apks":[{"file":"base.apk"},{"file":"split_config.x86_64.apk"}]}"""),
                    ("base.apk", "stub"), ("split_config.x86_64.apk", "stub"));

                // arm64-only bundle + armeabi-v7a-only bundle
                CreateZipArchive(Path.Combine(dir, "arm64_app.xapk"),
                    ("manifest.json", """{"package_name":"com.example.arm64","version_name":"1.2","version_code":12,"min_sdk_version":24,"split_apks":[{"file":"base.apk"},{"file":"split_config.arm64_v8a.apk"}]}"""),
                    ("base.apk", "stub"), ("split_config.arm64_v8a.apk", "stub"));
                CreateZipArchive(Path.Combine(dir, "arm32_app.xapk"),
                    ("manifest.json", """{"package_name":"com.example.arm32","version_name":"1.0","version_code":10,"min_sdk_version":24,"split_apks":[{"file":"base.apk"},{"file":"split_config.armeabi_v7a.apk"}]}"""),
                    ("base.apk", "stub"), ("split_config.armeabi_v7a.apk", "stub"));

                var api33X64Only = MakeTargetImage(33, "x86_64", new[] { "x86_64" });
                var api34Bridged = MakeTargetImage(34, "x86_64", new[] { "x86_64", "arm64-v8a" }, "libndk_translation.so");

                using var svc = new ApkInventoryService();
                var rep33 = await svc.ScanDirectoryAsync(dir, targetSystemImage: api33X64Only);

                // Duplicate package & multiple versions grouped in O(1) dictionary
                Assert.Contains("com.androidsynccontrol.qa.demo", rep33.DuplicatePackageIds);
                Assert.Equal(2, rep33.PackagesById["com.androidsynccontrol.qa.demo"].Count);
                Assert.All(rep33.PackagesById["com.androidsynccontrol.qa.demo"], p => Assert.Equal(ApkOwnershipScope.ProjectOwnedQa, p.OwnershipScope));

                // Unsupported ABI on x86_64-only API 33
                Assert.Equal(ApkCompatibilityStatus.IncompatibleAbi, rep33.CompatibilityAssessments.Single(a => a.Package.FileName == "arm64_app.xapk").Status);
                Assert.Equal(ApkCompatibilityStatus.IncompatibleAbi, rep33.CompatibilityAssessments.Single(a => a.Package.FileName == "arm32_app.xapk").Status);

                // Native bridge support on API 34 (arm64-v8a supported via libndk_translation.so, arm32 still incompatible)
                var rep34 = await svc.ScanDirectoryAsync(dir, targetSystemImage: api34Bridged);
                var bridged = rep34.CompatibilityAssessments.Single(a => a.Package.FileName == "arm64_app.xapk");
                Assert.Equal(ApkCompatibilityStatus.CompatibleViaNativeBridge, bridged.Status);
                Assert.True(bridged.UsesNativeBridge);
                Assert.Equal(ApkCompatibilityStatus.IncompatibleAbi, rep34.CompatibilityAssessments.Single(a => a.Package.FileName == "arm32_app.xapk").Status);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task ApkInventory_CacheInvalidation_Concurrency_Cancellation_Backpressure_AndRepeatedDispose()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_003b_cache_{Guid.NewGuid():N}");
            try
            {
                string dir = Path.Combine(temp, "pkgs");
                Directory.CreateDirectory(dir);
                string f1 = CreateZipArchive(Path.Combine(dir, "a.xapk"),
                    ("manifest.json", """{"package_name":"com.androidsynccontrol.qa.a","version_name":"1.0","version_code":1,"min_sdk_version":24,"split_apks":[{"file":"base.apk"}]}"""),
                    ("base.apk", "stub"));
                CreateZipArchive(Path.Combine(dir, "b.xapk"),
                    ("manifest.json", """{"package_name":"com.androidsynccontrol.qa.b","version_name":"1.0","version_code":1,"min_sdk_version":24,"split_apks":[{"file":"base.apk"}]}"""),
                    ("base.apk", "stub"));

                using (var svc = new ApkInventoryService())
                {
                    var cold = await svc.ScanDirectoryAsync(dir);
                    Assert.Equal(0, cold.CacheHits);
                    Assert.Equal(2, cold.IncrementalReinspected);

                    // Concurrent warm scans (16 tasks) -> all cache hits
                    var tasks = Enumerable.Range(0, 16).Select(_ => svc.ScanDirectoryAsync(dir)).ToArray();
                    var warmAll = await Task.WhenAll(tasks);
                    Assert.All(warmAll, r => { Assert.Equal(2, r.CacheHits); Assert.Equal(0, r.IncrementalReinspected); });

                    // Touch ONLY file a.xapk -> incremental reinspects 1, cache hits 1
                    File.SetLastWriteTimeUtc(f1, File.GetLastWriteTimeUtc(f1).AddSeconds(5));
                    var inc = await svc.ScanDirectoryAsync(dir);
                    Assert.Equal(1, inc.CacheHits);
                    Assert.Equal(1, inc.IncrementalReinspected);

                    // Cancellation
                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.ScanDirectoryAsync(dir, ct: cts.Token));
                }

                // Low-memory backpressure defers background SHA-256 hashing
                string cfgPath = Path.Combine(temp, "host-cfg.json");
                string storeDir = Path.Combine(temp, "storage");
                Directory.CreateDirectory(storeDir);
                var lowSnap = new HostHardwareSnapshot(
                    "Windows 11", "X64", 8, 8L * 1024 * 1024 * 1024, 350L * 1024 * 1024,
                    Array.Empty<HostGpuAdapter>(), new HostDiskInfo("C:\\", 100L * 1024 * 1024 * 1024, 20L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow, new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 350L * 1024 * 1024, 96));

                using (var ctrl = new HostInfrastructureController(cfgPath, storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowSnap),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.None, false, false, false, "None"))))
                {
                    await ctrl.InitializeAsync();
                    var bgRep = await ctrl.ApkInventory.ScanDirectoryAsync(dir, computeIntegrityHashes: true, isBackgroundOperation: true);
                    Assert.True(bgRep.BackgroundWorkDeferred);
                    Assert.False(bgRep.IntegrityHashesComputed);
                    Assert.Equal(MemoryPressureLevel.Critical, bgRep.HostPressureLevel);
                }

                // Repeated init/dispose (10x) + ObjectDisposedException guard
                for (int i = 0; i < 10; i++)
                {
                    var s = new ApkInventoryService();
                    var r = await s.ScanDirectoryAsync(dir);
                    Assert.Equal(2, r.TotalFilesScanned);
                    s.Dispose();
                    await Assert.ThrowsAsync<ObjectDisposedException>(() => s.ScanDirectoryAsync(dir));
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task DevTools_ProxyPin_Missing_InvalidExe_DegradedDeps_ValidManualLaunch_AndDispose()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_003b_pp_{Guid.NewGuid():N}");
            try
            {
                // 13. Missing development tool
                using (var disc = new DevelopmentToolDiscovery(envReaderOverride: _ => null))
                {
                    var miss = await disc.DiscoverProxyPinAsync(rootOverride: Path.Combine(temp, "missing_pp"));
                    Assert.Equal(DevelopmentToolAvailability.NotInstalled, miss.Availability);
                    Assert.False(miss.AutoLaunchPermitted);
                }

                // 14A. Invalid executable (non-PE bytes) -> InvalidExecutable, manual launch refused
                string badToolDir = Path.Combine(temp, "bad_pp");
                Directory.CreateDirectory(Path.Combine(badToolDir, "bin-win"));
                File.WriteAllText(Path.Combine(badToolDir, "pubspec.yaml"), "name: proxypin\nversion: 1.4.1+42\n");
                File.WriteAllText(Path.Combine(badToolDir, "LICENSE"), "Apache License\nVersion 2.0");
                File.WriteAllText(Path.Combine(badToolDir, "bin-win", "ProxyPin.exe"), "NOT_A_PE_BINARY");

                using (var disc = new DevelopmentToolDiscovery())
                {
                    var bad = await disc.DiscoverProxyPinAsync(rootOverride: badToolDir);
                    Assert.Equal(DevelopmentToolAvailability.InvalidExecutable, bad.Availability);
                    Assert.False(bad.PeHeaderValid);
                    var launchRes = await disc.TryLaunchToolManualAsync("proxypin", rootOverride: badToolDir);
                    Assert.False(launchRes.Launched);
                }

                // 14B. Valid PE but missing runtime DLLs -> DegradedMissingDependency
                string degDir = Path.Combine(temp, "deg_pp");
                Directory.CreateDirectory(Path.Combine(degDir, "bin-win"));
                File.WriteAllBytes(Path.Combine(degDir, "bin-win", "ProxyPin.exe"), CreateMinimalValidPeHeader());
                using (var disc = new DevelopmentToolDiscovery())
                {
                    var deg = await disc.DiscoverProxyPinAsync(rootOverride: degDir);
                    Assert.Equal(DevelopmentToolAvailability.DegradedMissingDependency, deg.Availability);
                    Assert.True(deg.PeHeaderValid);
                    Assert.NotEmpty(deg.MissingDependencies);
                }

                // 14C. Complete valid PE + runtime deps -> Available + manual launch delegate works + concurrent cache + repeated dispose
                string okDir = Path.Combine(temp, "ok_pp");
                string okBin = Path.Combine(okDir, "bin-win");
                Directory.CreateDirectory(Path.Combine(okBin, "data", "flutter_assets"));
                File.WriteAllText(Path.Combine(okDir, "pubspec.yaml"), "name: proxypin\nversion: 1.4.1+42\n");
                File.WriteAllText(Path.Combine(okDir, "LICENSE"), "Apache License\nVersion 2.0");
                File.WriteAllBytes(Path.Combine(okBin, "ProxyPin.exe"), CreateMinimalValidPeHeader());
                foreach (string dep in new[] { "flutter_windows.dll", "msvcp140.dll", "vcruntime140.dll", Path.Combine("data", "app.so"), Path.Combine("data", "icudtl.dat") })
                    File.WriteAllBytes(Path.Combine(okBin, dep), new byte[] { 1, 2, 3, 4 });

                int launchCount = 0;
                for (int cycle = 0; cycle < 5; cycle++)
                {
                    var disc = new DevelopmentToolDiscovery(manualProcessLauncherOverride: (_, _) => { Interlocked.Increment(ref launchCount); return 4242; });
                    var concurrent = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => disc.DiscoverProxyPinAsync(rootOverride: okDir, computeIntegrityHash: true)));
                    Assert.Equal(1, disc.DiscoveriesExecuted);
                    Assert.All(concurrent, d =>
                    {
                        Assert.Equal(DevelopmentToolAvailability.Available, d.Availability);
                        Assert.Equal("1.4.1+42", d.Version);
                        Assert.Equal("Apache-2.0", d.License);
                        Assert.NotNull(d.ExecutableSha256);
                    });

                    var launched = await disc.TryLaunchToolManualAsync("proxypin", rootOverride: okDir);
                    Assert.True(launched.Launched);
                    Assert.Equal(4242, launched.ProcessId);

                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disc.DiscoverProxyPinAsync(rootOverride: okDir, ct: cts.Token));

                    disc.Dispose();
                    await Assert.ThrowsAsync<ObjectDisposedException>(() => disc.DiscoverProxyPinAsync(rootOverride: okDir));
                }
                Assert.Equal(5, launchCount);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task LiveWorkspace_ReadOnlyApkInventory_AndProxyPinDiagnostics_Benchmark()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_003b_live_{Guid.NewGuid():N}");
            try
            {
                string cfgPath = Path.Combine(temp, "host-cfg.json");
                string storeDir = Path.Combine(temp, "storage");
                Directory.CreateDirectory(storeDir);

                using var ctrl = new HostInfrastructureController(cfgPath, storeDir);
                await ctrl.InitializeAsync();

                // Select android-33 baseline if SDK available
                SystemImageCompatibilityReport? targetImg = null;
                var sdkCaps = await ctrl.SdkDiscovery.DiscoverAsync();
                var api33 = sdkCaps.InstalledSystemImages.FirstOrDefault(i =>
                    string.Equals(i.ApiLevel, "android-33", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(i.ApiLevel, "33", StringComparison.OrdinalIgnoreCase));
                if (api33 is not null)
                    targetImg = await ctrl.SystemImageValidator.EvaluateSystemImageAsync(api33.InstallPath);

                // 1. Live read-only scan of workspace apks/ (metadata-first cold vs warm benchmark)
                long apkAlloc0 = GC.GetTotalAllocatedBytes(precise: true);
                var swApkCold = Stopwatch.StartNew();
                var apkCold = await ctrl.ApkInventory.ScanDirectoryAsync(targetSystemImage: targetImg, computeIntegrityHashes: false, forceRefresh: true);
                swApkCold.Stop();
                long apkColdAlloc = GC.GetTotalAllocatedBytes(precise: true) - apkAlloc0;

                long apkWarmAlloc0 = GC.GetTotalAllocatedBytes(precise: true);
                var swApkWarm = Stopwatch.StartNew();
                for (int i = 0; i < 20; i++)
                {
                    var w = await ctrl.ApkInventory.ScanDirectoryAsync(targetSystemImage: targetImg, computeIntegrityHashes: false);
                    Assert.Equal(apkCold.TotalFilesScanned, w.CacheHits);
                }
                swApkWarm.Stop();
                double apkWarmMs = swApkWarm.Elapsed.TotalMilliseconds / 20.0;
                long apkWarmAlloc = (GC.GetTotalAllocatedBytes(precise: true) - apkWarmAlloc0) / 20;

                _output.WriteLine($"[L4-003B APKS] Dir={apkCold.SourceDirectory} | Exists={apkCold.DirectoryExists} | Count={apkCold.TotalFilesScanned} | Cold={swApkCold.Elapsed.TotalMilliseconds:F2} ms (Alloc={apkColdAlloc:N0} B) | Warm={apkWarmMs:F3} ms/call (Alloc={apkWarmAlloc:N0} B/call)");
                foreach (var a in apkCold.CompatibilityAssessments)
                {
                    var p = a.Package;
                    _output.WriteLine($"  - {p.FileName} ({p.FileSizeBytes / (1024.0 * 1024.0):F2} MB) | Format={p.ArchiveFormat} | Integrity={p.IntegrityStatus} | Pkg={p.PackageName ?? "?"} | Ver={p.VersionName ?? "?"} ({p.VersionCode?.ToString() ?? "?"}) | SDK={p.MinSdkVersion?.ToString() ?? "?"}/{p.TargetSdkVersion?.ToString() ?? "?"} | ABIs=[{string.Join(",", p.SupportedAbis)}] | Splits={p.SplitEntries.Count} ({p.SplitStatus}) | Scope={p.OwnershipScope} | Compat={a.Status} | Sign={p.Signing.SigningSchemeSummary} ({p.Signing.CertificateSha256?[..12] ?? "n/a"})");
                }

                // 2. Live read-only ProxyPin discovery (NO auto-launch!) + Cold/Warm benchmark
                var swPpCold = Stopwatch.StartNew();
                var ppCold = await ctrl.DevelopmentTools.DiscoverProxyPinAsync(computeIntegrityHash: true, forceRefresh: true);
                swPpCold.Stop();

                var swPpWarm = Stopwatch.StartNew();
                for (int i = 0; i < 50; i++)
                {
                    var pw = await ctrl.DevelopmentTools.DiscoverProxyPinAsync(computeIntegrityHash: true);
                    Assert.Equal(ppCold.Availability, pw.Availability);
                }
                swPpWarm.Stop();
                double ppWarmMs = swPpWarm.Elapsed.TotalMilliseconds / 50.0;

                Assert.False(ppCold.AutoLaunchPermitted);
                Assert.Equal(DevelopmentToolScopePolicy.AuthorizedQaAndDevOnly, ppCold.ScopePolicy);
                _output.WriteLine($"[L4-003B PROXYPIN] Availability={ppCold.Availability} | Version={ppCold.Version ?? "?"} | License={ppCold.License} | PeValid={ppCold.PeHeaderValid} | Exe={ppCold.ExecutablePath ?? "none"} ({ppCold.ExecutableSizeBytes ?? 0:N0} B) | Sha256={ppCold.ExecutableSha256?[..16] ?? "n/a"}... | DepsPresent={ppCold.RequiredDependenciesPresent.Count} Missing={ppCold.MissingDependencies.Count} | Cold={swPpCold.Elapsed.TotalMilliseconds:F2} ms | Warm={ppWarmMs:F4} ms/call");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}

