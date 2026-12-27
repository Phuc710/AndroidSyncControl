using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.NativeRuntime;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.NativeRuntime
{
    [Collection("PerformanceBenchmarks")]
    public sealed class NativeToolchainAndElfTests
    {
        private readonly ITestOutputHelper _output;

        public NativeToolchainAndElfTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static string? FindRepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir, "AndroidSyncControl.sln")))
                    return dir;
                dir = Directory.GetParent(dir)?.FullName;
            }
            return null;
        }

        private static string? ResolveRealSdkRoot()
        {
            string? envSdk = Environment.GetEnvironmentVariable("ANDROID_HOME")
                             ?? Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT");
            if (!string.IsNullOrWhiteSpace(envSdk) && Directory.Exists(envSdk))
                return envSdk;

            string localSdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk");
            if (Directory.Exists(localSdk)) return localSdk;

            string cSdk = @"C:\Android\Sdk";
            return Directory.Exists(cSdk) ? cSdk : null;
        }

        private static string CreateSyntheticNdkSdk(string tempRoot, bool includeNdk = true, bool includeClangPp = true)
        {
            string sdk = Path.Combine(tempRoot, "sdk");
            Directory.CreateDirectory(Path.Combine(sdk, "platform-tools"));
            Directory.CreateDirectory(Path.Combine(sdk, "emulator"));
            Directory.CreateDirectory(Path.Combine(sdk, "platforms", "android-34"));
            File.WriteAllText(Path.Combine(sdk, "platforms", "android-34", "android.jar"), "jar");
            File.WriteAllText(Path.Combine(sdk, "platform-tools", "adb.exe"), "stub");
            File.WriteAllText(Path.Combine(sdk, "emulator", "emulator.exe"), "stub");

            if (includeNdk)
            {
                string ndk = Path.Combine(sdk, "ndk", "27.2.12479018");
                string bin = Path.Combine(ndk, "toolchains", "llvm", "prebuilt", "windows-x86_64", "bin");
                string sysroot = Path.Combine(ndk, "toolchains", "llvm", "prebuilt", "windows-x86_64", "sysroot");
                Directory.CreateDirectory(bin);
                Directory.CreateDirectory(sysroot);
                Directory.CreateDirectory(Path.Combine(ndk, "meta"));

                File.WriteAllText(Path.Combine(ndk, "source.properties"),
                    "Pkg.Desc = Android NDK\nPkg.Revision = 27.2.12479018\nPkg.ReleaseName = r27c\n");
                File.WriteAllText(Path.Combine(ndk, "meta", "abis.json"),
                    "{\"armeabi-v7a\":{},\"arm64-v8a\":{},\"x86\":{},\"x86_64\":{}}");
                File.WriteAllText(Path.Combine(ndk, "meta", "platforms.json"),
                    "{\"min\":21,\"max\":35}");

                File.WriteAllText(Path.Combine(bin, "clang.exe"), "stub");
                if (includeClangPp) File.WriteAllText(Path.Combine(bin, "clang++.exe"), "stub");
                File.WriteAllText(Path.Combine(bin, "ld.lld.exe"), "stub");
                File.WriteAllText(Path.Combine(bin, "llvm-readelf.exe"), "stub");
                File.WriteAllText(Path.Combine(bin, "llvm-objdump.exe"), "stub");
                File.WriteAllText(Path.Combine(bin, "llvm-nm.exe"), "stub");
                File.WriteAllText(Path.Combine(bin, "llvm-strip.exe"), "stub");
            }

            return sdk;
        }

        private static byte[] CreateValidElf64Bytes(ushort eMachine = 62, ushort eType = 3, bool littleEndian = true, int extraSize = 128)
        {
            byte[] buf = new byte[64 + extraSize];
            buf[0] = 0x7F; buf[1] = (byte)'E'; buf[2] = (byte)'L'; buf[3] = (byte)'F';
            buf[4] = 2; // ELFCLASS64
            buf[5] = (byte)(littleEndian ? 1 : 2);
            buf[6] = 1; // EV_CURRENT

            Span<byte> s = buf;
            if (littleEndian)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(s[16..18], eType);
                BinaryPrimitives.WriteUInt16LittleEndian(s[18..20], eMachine);
                BinaryPrimitives.WriteUInt32LittleEndian(s[20..24], 1);
                BinaryPrimitives.WriteUInt64LittleEndian(s[32..40], 64); // e_phoff
                BinaryPrimitives.WriteUInt16LittleEndian(s[52..54], 64); // e_ehsize
                BinaryPrimitives.WriteUInt16LittleEndian(s[54..56], 56); // e_phentsize
                BinaryPrimitives.WriteUInt16LittleEndian(s[56..58], 1);  // e_phnum
            }
            else
            {
                BinaryPrimitives.WriteUInt16BigEndian(s[16..18], eType);
                BinaryPrimitives.WriteUInt16BigEndian(s[18..20], eMachine);
                BinaryPrimitives.WriteUInt32BigEndian(s[20..24], 1);
                BinaryPrimitives.WriteUInt64BigEndian(s[32..40], 64);
                BinaryPrimitives.WriteUInt16BigEndian(s[52..54], 64);
                BinaryPrimitives.WriteUInt16BigEndian(s[54..56], 56);
                BinaryPrimitives.WriteUInt16BigEndian(s[56..58], 1);
            }
            return buf;
        }

        private static HypervisorCapabilityService CreateStubHypervisor() => new();

        private static HostInfrastructureController CreateTempController(string tempDir, string? sdkPath, long availMb = 8192)
        {
            string cfgPath = Path.Combine(tempDir, "host.json");
            new AtomicConfigStore<HostInfrastructureConfig>(cfgPath, 1).Save(new HostInfrastructureConfig
            {
                VirtualizationPolicy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkPath }
            });
            var hw = new HostHardwareSnapshot(
                "Windows 11", "X64", 8, 16L * 1024 * 1024 * 1024, availMb * 1024L * 1024L,
                Array.Empty<HostGpuAdapter>(),
                new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, 16L * 1024 * 1024 * 1024, availMb * 1024L * 1024L, 40));
            var hv = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX");
            return new HostInfrastructureController(
                cfgPath,
                tempDir,
                hardwareProbeOverride: _ => Task.FromResult(hw),
                hypervisorProbeOverride: _ => Task.FromResult(hv));
        }

        private static Task<ProcessExecutionResult> StubSuccessRunner(string exe, string args, TimeSpan timeout, CancellationToken ct)
        {
            string stdout = exe.EndsWith("clang.exe", StringComparison.OrdinalIgnoreCase)
                ? "Android (12470979) clang version 18.0.3\nTarget: x86_64-w64-windows-gnu"
                : string.Empty;
            return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, stdout, string.Empty, null, 1024 * 1024));
        }

        // 01. Valid NDK installation
        [Fact]
        public async Task T01_ValidNdkInstallation_DiscoveredProperly()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t01_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp);
                using var ctrl = CreateTempController(temp, sdk);
                await ctrl.InitializeAsync();
                var hv = CreateStubHypervisor();
                using var sdkSvc = new AndroidSdkDiscoveryService(ctrl.Config.VirtualizationPolicy, hv, ctrl, StubSuccessRunner);
                using var nativeSvc = new NativeToolchainDiscoveryService(sdkSvc, StubSuccessRunner);

                var inv = await nativeSvc.DiscoverAsync();
                Assert.Equal(CapabilityState.Available, inv.NdkState);
                Assert.Equal("27.2.12479018", inv.NdkVersion);
                Assert.Equal("r27c", inv.NdkReleaseName);
                Assert.Equal("18.0.3", inv.ClangCompiler.Version);
                Assert.True(inv.CanCompileNativeX86_64);
                Assert.Equal(21, inv.MinApiLevel);
                Assert.Equal(35, inv.MaxApiLevel);
                Assert.Contains("x86_64", inv.SupportedAbis);
                Assert.Contains("arm64-v8a", inv.SupportedAbis);
            }
            finally { Directory.Delete(temp, true); }
        }

        // 02. Missing NDK
        [Fact]
        public async Task T02_MissingNdk_ReportedUnavailable()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t02_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp, includeNdk: false);
                using var ctrl = CreateTempController(temp, sdk);
                await ctrl.InitializeAsync();
                var hv = CreateStubHypervisor();
                using var sdkSvc = new AndroidSdkDiscoveryService(ctrl.Config.VirtualizationPolicy, hv, ctrl, StubSuccessRunner);
                using var nativeSvc = new NativeToolchainDiscoveryService(sdkSvc, StubSuccessRunner);

                var inv = await nativeSvc.DiscoverAsync();
                Assert.Equal(CapabilityState.Available, inv.SdkState);
                Assert.Equal(CapabilityState.Unavailable, inv.NdkState);
                Assert.False(inv.CanCompileNativeX86_64);
            }
            finally { Directory.Delete(temp, true); }
        }

        // 03. Missing bundled compiler
        [Fact]
        public async Task T03_MissingBundledClangPlusPlus_BlocksNativeCompile()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t03_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp, includeNdk: true, includeClangPp: false);
                using var ctrl = CreateTempController(temp, sdk);
                await ctrl.InitializeAsync();
                var hv = CreateStubHypervisor();
                using var sdkSvc = new AndroidSdkDiscoveryService(ctrl.Config.VirtualizationPolicy, hv, ctrl, StubSuccessRunner);
                using var nativeSvc = new NativeToolchainDiscoveryService(sdkSvc, StubSuccessRunner);

                var inv = await nativeSvc.DiscoverAsync();
                Assert.Equal(CapabilityState.Available, inv.NdkState);
                Assert.Equal(CapabilityState.Unavailable, inv.ClangPlusPlusCompiler.State);
                Assert.False(inv.CanCompileNativeX86_64);
                Assert.Contains("NDK bundled clang++.exe", inv.MissingDependencies);
            }
            finally { Directory.Delete(temp, true); }
        }

        // 04. Invalid SDK configuration
        [Fact]
        public async Task T04_InvalidSdkConfiguration_FailsGracefully()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t04_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string missingSdk = Path.Combine(temp, "non_existent_sdk");
                using var ctrl = CreateTempController(temp, missingSdk);
                var hv = CreateStubHypervisor();
                using var sdkSvc = new AndroidSdkDiscoveryService(ctrl.Config.VirtualizationPolicy, hv, ctrl, StubSuccessRunner, _ => null);
                using var nativeSvc = new NativeToolchainDiscoveryService(sdkSvc, StubSuccessRunner);

                var inv = await nativeSvc.DiscoverAsync();
                Assert.Equal(CapabilityState.Unavailable, inv.SdkState);
                Assert.Equal(CapabilityState.Unavailable, inv.NdkState);
                Assert.False(inv.IsNativeToolchainReady);
            }
            finally { Directory.Delete(temp, true); }
        }

        // 05. Unsupported build target
        [Fact]
        public async Task T05_UnsupportedBuildTarget_Rejected()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t05_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp);
                using var ctrl = CreateTempController(temp, sdk);
                await ctrl.InitializeAsync();
                var hv = CreateStubHypervisor();
                using var sdkSvc = new AndroidSdkDiscoveryService(ctrl.Config.VirtualizationPolicy, hv, ctrl, StubSuccessRunner);
                using var nativeSvc = new NativeToolchainDiscoveryService(sdkSvc, StubSuccessRunner);

                var inv = await nativeSvc.DiscoverAsync();
                var abiRep = NativeAbiCompatibilityEvaluator.Evaluate("mips64", 21, inv);
                Assert.Equal(ElfVerificationStatus.Unsupported, abiRep.Status);
                Assert.False(abiRep.CanCompileForTargetAbi);
            }
            finally { Directory.Delete(temp, true); }
        }

        // 06. Valid project-owned ELF
        [Fact]
        public void T06_ValidElf64SharedObject_ParsedAndVerified()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t06_{Guid.NewGuid():N}.so");
            try
            {
                File.WriteAllBytes(temp, CreateValidElf64Bytes(eMachine: 62, eType: 3));
                var rep = ElfMetadataReader.InspectFile(temp);
                Assert.Equal(ElfVerificationStatus.Valid, rep.Status);
                Assert.Equal(ElfClass.Elf64, rep.ElfClass);
                Assert.Equal(ElfByteOrder.LittleEndian, rep.ByteOrder);
                Assert.Equal(ElfFileType.SharedObject, rep.FileType);
                Assert.Equal("x86_64", rep.MappedAbi);
                Assert.True(rep.IsValidSharedLibrary);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        // 07. Invalid ELF magic
        [Fact]
        public void T07_InvalidElfMagic_ReturnsInvalid()
        {
            byte[] bad = CreateValidElf64Bytes();
            bad[0] = (byte)'M'; bad[1] = (byte)'Z';
            var rep = ElfMetadataReader.ParseHeaderSpan(bad, "bad.so", bad.Length);
            Assert.Equal(ElfVerificationStatus.Invalid, rep.Status);
            Assert.False(rep.IsValidSharedLibrary);
        }

        // 08. Truncated ELF header
        [Fact]
        public void T08_TruncatedElfHeader_ReturnsInvalid()
        {
            byte[] tiny = new byte[24];
            tiny[0] = 0x7F; tiny[1] = (byte)'E'; tiny[2] = (byte)'L'; tiny[3] = (byte)'F';
            var rep = ElfMetadataReader.ParseHeaderSpan(tiny, "tiny.so", tiny.Length);
            Assert.Equal(ElfVerificationStatus.Invalid, rep.Status);
        }

        // 09. Invalid header offsets
        [Fact]
        public void T09_InvalidHeaderOffsets_ReturnsInvalid()
        {
            byte[] bad = CreateValidElf64Bytes();
            BinaryPrimitives.WriteUInt64LittleEndian(bad.AsSpan(32, 8), 999_999UL); // e_phoff > fileLength
            var rep = ElfMetadataReader.ParseHeaderSpan(bad, "oob.so", bad.Length);
            Assert.Equal(ElfVerificationStatus.Invalid, rep.Status);
        }

        // 10. Integer overflow boundary
        [Fact]
        public void T10_IntegerOverflowBoundary_ReturnsInvalid()
        {
            byte[] ovf = CreateValidElf64Bytes();
            BinaryPrimitives.WriteUInt64LittleEndian(ovf.AsSpan(32, 8), ulong.MaxValue - 16);
            BinaryPrimitives.WriteUInt16LittleEndian(ovf.AsSpan(54, 2), 64);
            BinaryPrimitives.WriteUInt16LittleEndian(ovf.AsSpan(56, 2), 10);
            var rep = ElfMetadataReader.ParseHeaderSpan(ovf, "ovf.so", ovf.Length);
            Assert.Equal(ElfVerificationStatus.Invalid, rep.Status);
        }

        // 11. ABI mismatch
        [Fact]
        public async Task T11_AbiMismatch_Arm64ElfAgainstX86_64Image_Detected()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t11_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp);
                using var ctrl = CreateTempController(temp, sdk);
                await ctrl.InitializeAsync();
                var hv = CreateStubHypervisor();
                using var sdkSvc = new AndroidSdkDiscoveryService(ctrl.Config.VirtualizationPolicy, hv, ctrl, StubSuccessRunner);
                using var nativeSvc = new NativeToolchainDiscoveryService(sdkSvc, StubSuccessRunner);
                var inv = await nativeSvc.DiscoverAsync();

                byte[] armElfBytes = CreateValidElf64Bytes(eMachine: 183, eType: 3);
                var elfRep = ElfMetadataReader.ParseHeaderSpan(armElfBytes, "arm64.so", armElfBytes.Length);
                var img = new InstalledSystemImage("34", "google_apis", "x86_64", sdk, true);

                var abiRep = NativeAbiCompatibilityEvaluator.Evaluate("x86_64", 21, inv, elfRep, img);
                Assert.Equal(ElfVerificationStatus.Invalid, abiRep.Status);
                Assert.False(abiRep.IsCompatibleWithSystemImage);
                Assert.False(abiRep.LiveExecutionVerified);
            }
            finally { Directory.Delete(temp, true); }
        }

        // 12. Unsupported API requirement
        [Fact]
        public async Task T12_UnsupportedApiRequirement_Rejected()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t12_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp);
                using var ctrl = CreateTempController(temp, sdk);
                await ctrl.InitializeAsync();
                var hv = CreateStubHypervisor();
                using var sdkSvc = new AndroidSdkDiscoveryService(ctrl.Config.VirtualizationPolicy, hv, ctrl, StubSuccessRunner);
                using var nativeSvc = new NativeToolchainDiscoveryService(sdkSvc, StubSuccessRunner);
                var inv = await nativeSvc.DiscoverAsync();

                var lowApi = NativeAbiCompatibilityEvaluator.Evaluate("x86_64", 16, inv);
                var highApi = NativeAbiCompatibilityEvaluator.Evaluate("x86_64", 99, inv);
                Assert.Equal(ElfVerificationStatus.Unsupported, lowApi.Status);
                Assert.Equal(ElfVerificationStatus.Unsupported, highApi.Status);
            }
            finally { Directory.Delete(temp, true); }
        }

        // 13, 15, 16, 20: Real NDK compile + incremental cache + stale source invalidation + deterministic cleanup
        [Fact]
        public async Task T13_T15_T16_T20_RealNdkCompile_Cache_Invalidation_And_Cleanup()
        {
            string? realSdk = ResolveRealSdkRoot();
            string? repoRoot = FindRepoRoot();
            if (realSdk is null || repoRoot is null || !Directory.Exists(Path.Combine(realSdk, "ndk")))
                return; // Skip only if host has no NDK installed

            string fixtureSrc = Path.Combine(repoRoot, "tests", "AndroidNativeQaFixture");
            Assert.True(Directory.Exists(fixtureSrc));

            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_realbuild_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                // Copy fixture so T16 can safely mutate a file without touching repo source
                string copiedFixture = Path.Combine(temp, "fixture");
                CopyDirectory(fixtureSrc, copiedFixture);
                string outDir = Path.Combine(temp, "out");

                using var ctrl = CreateTempController(temp, realSdk);
                await ctrl.InitializeAsync();

                // T13: Cold native compile with real NDK clang++
                var r1 = await ctrl.NativeBuildVerifier.BuildAndVerifyFixtureAsync(
                    "native_qa_fixture", copiedFixture, outDir, "x86_64", 21);

                Assert.True(r1.Succeeded, r1.ErrorMessage);
                Assert.False(r1.CacheHit);
                Assert.NotNull(r1.ElfVerification);
                Assert.Equal(ElfVerificationStatus.Valid, r1.ElfVerification!.Status);
                Assert.True(r1.ElfVerification.IsValidSharedLibrary);
                Assert.Equal("x86_64", r1.ElfVerification.MappedAbi);
                Assert.NotNull(r1.AbiCompatibility);
                Assert.False(r1.AbiCompatibility!.LiveExecutionVerified);
                Assert.True(r1.ArtifactSizeBytes > 0);
                Assert.False(string.IsNullOrEmpty(r1.ArtifactSha256));

                // T15: Incremental build cache hit
                var r2 = await ctrl.NativeBuildVerifier.BuildAndVerifyFixtureAsync(
                    "native_qa_fixture", copiedFixture, outDir, "x86_64", 21);
                Assert.True(r2.Succeeded);
                Assert.True(r2.CacheHit);
                Assert.Equal(r1.ArtifactSha256, r2.ArtifactSha256);

                // T16: Modify source -> stale cache invalidated & rebuilt
                string cpp = Path.Combine(copiedFixture, "src", "native_qa_core.cpp");
                File.AppendAllText(cpp, "\n// cache invalidation marker\n");
                var r3 = await ctrl.NativeBuildVerifier.BuildAndVerifyFixtureAsync(
                    "native_qa_fixture", copiedFixture, outDir, "x86_64", 21);
                Assert.True(r3.Succeeded);
                Assert.False(r3.CacheHit);
                Assert.True(r3.StaleCacheInvalidated);

                // T20: Deterministic cleanup
                var r4 = await ctrl.NativeBuildVerifier.BuildAndVerifyFixtureAsync(
                    "native_qa_fixture", copiedFixture, outDir, "x86_64", 21, cleanupAfterVerify: true);
                Assert.True(r4.Succeeded);
                Assert.True(r4.CleanupVerified);
                Assert.Null(r4.OutputSharedLibraryPath);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 14. Native compile failure
        [Fact]
        public async Task T14_NativeCompileFailure_ReturnsStructuredFailure()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t14_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp);
                string badFixture = Path.Combine(temp, "bad_fixture");
                Directory.CreateDirectory(badFixture);
                File.WriteAllText(Path.Combine(badFixture, "broken.cpp"), "int broken( { return ; }");

                static Task<ProcessExecutionResult> FailRunner(string exe, string args, TimeSpan t, CancellationToken ct) =>
                    exe.EndsWith("clang.exe", StringComparison.OrdinalIgnoreCase)
                        ? StubSuccessRunner(exe, args, t, ct)
                        : Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.ProcessFailure, 1, "", "error: expected ')'", "compile error", 0));

                using var ctrl = CreateTempController(temp, sdk);
                await ctrl.InitializeAsync();
                var hv = CreateStubHypervisor();
                using var sdkSvc = new AndroidSdkDiscoveryService(ctrl.Config.VirtualizationPolicy, hv, ctrl, FailRunner);
                using var nativeSvc = new NativeToolchainDiscoveryService(sdkSvc, FailRunner);
                using var builder = new NativeBuildVerificationService(nativeSvc, ctrl, FailRunner);

                var res = await builder.BuildAndVerifyFixtureAsync("broken", badFixture, Path.Combine(temp, "out"));
                Assert.False(res.Succeeded);
                Assert.Contains("expected ')'", res.ErrorMessage);
            }
            finally { Directory.Delete(temp, true); }
        }

        // 17. Concurrent discovery (single-flight)
        [Fact]
        public async Task T17_ConcurrentDiscovery_CoalescesIntoSingleProbe()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t17_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp);
                int clangProbes = 0;
                async Task<ProcessExecutionResult> CountingRunner(string exe, string args, TimeSpan t, CancellationToken ct)
                {
                    if (exe.EndsWith("clang.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref clangProbes);
                        await Task.Delay(30, ct);
                    }
                    return await StubSuccessRunner(exe, args, t, ct);
                }

                using var ctrl = CreateTempController(temp, sdk);
                await ctrl.InitializeAsync();
                var hv = CreateStubHypervisor();
                using var sdkSvc = new AndroidSdkDiscoveryService(ctrl.Config.VirtualizationPolicy, hv, ctrl, CountingRunner);
                using var nativeSvc = new NativeToolchainDiscoveryService(sdkSvc, CountingRunner);

                var tasks = Enumerable.Range(0, 20).Select(_ => nativeSvc.DiscoverAsync()).ToArray();
                var results = await Task.WhenAll(tasks);

                Assert.All(results, r => Assert.Equal("27.2.12479018", r.NdkVersion));
                Assert.Equal(1, Volatile.Read(ref clangProbes));
            }
            finally { Directory.Delete(temp, true); }
        }

        // 18. Cancellation
        [Fact]
        public async Task T18_Cancellation_PropagatesCleanly()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t18_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp);
                string fixture = Path.Combine(temp, "fix");
                Directory.CreateDirectory(fixture);
                File.WriteAllText(Path.Combine(fixture, "ok.cpp"), "int f() { return 1; }");

                using var ctrl = CreateTempController(temp, sdk);
                using var cts = new CancellationTokenSource();
                cts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await ctrl.NativeBuildVerifier.BuildAndVerifyFixtureAsync("fix", fixture, Path.Combine(temp, "out"), ct: cts.Token));
            }
            finally { Directory.Delete(temp, true); }
        }

        // 19. Insufficient host resources
        [Fact]
        public async Task T19_InsufficientHostResources_BuildAdmissionRejected()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t19_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp);
                string fixture = Path.Combine(temp, "fix");
                Directory.CreateDirectory(fixture);
                File.WriteAllText(Path.Combine(fixture, "ok.cpp"), "int f() { return 1; }");

                using var ctrl = CreateTempController(temp, sdk, availMb: 128); // Below safe build minimum
                await ctrl.InitializeAsync();
                var res = await ctrl.NativeBuildVerifier.BuildAndVerifyFixtureAsync("fix", fixture, Path.Combine(temp, "out"));
                Assert.False(res.Succeeded);
                Assert.Equal(BuildAdmissionDecision.Rejected, res.AdmissionPlan.Decision);
            }
            finally { Directory.Delete(temp, true); }
        }

        // 21. Diagnostic integration
        [Fact]
        public async Task T21_DiagnosticIntegration_PopulatesNativeReadinessAxes()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_t21_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string sdk = CreateSyntheticNdkSdk(temp);
                using var ctrl = CreateTempController(temp, sdk);
                await ctrl.InitializeAsync();
                var diag = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync(forceRefresh: true);
                Assert.NotEqual(ReadinessState.NotTested, diag.NativeToolchainReadiness);
                Assert.NotEqual(ReadinessState.NotTested, diag.NativeAbiCompatibilityReadiness);
            }
            finally { Directory.Delete(temp, true); }
        }

        // Release Benchmark
        [Fact]
        public async Task ReleaseBenchmark_NativeToolchain_Elf_Abi_And_Compile()
        {
            string? realSdk = ResolveRealSdkRoot();
            string? repoRoot = FindRepoRoot();
            if (realSdk is null || repoRoot is null || !Directory.Exists(Path.Combine(realSdk, "ndk")))
                return;

            string fixtureSrc = Path.Combine(repoRoot, "tests", "AndroidNativeQaFixture");
            string temp = Path.Combine(Path.GetTempPath(), $"l5_001_bench_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                using var ctrl = CreateTempController(temp, realSdk);
                await ctrl.InitializeAsync();

                // Warm up JIT
                await ctrl.NativeToolchainDiscovery.DiscoverAsync(forceRefresh: true);

                // 1. Cold NDK Discovery (N=10)
                var coldDiscMs = new double[10];
                for (int i = 0; i < 10; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    await ctrl.NativeToolchainDiscovery.DiscoverAsync(forceRefresh: true);
                    coldDiscMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                }

                // 2. Warm Discovery Cache (N=100)
                var warmDiscMs = new double[100];
                for (int i = 0; i < 100; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    await ctrl.NativeToolchainDiscovery.DiscoverAsync(forceRefresh: false);
                    warmDiscMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                }

                var inv = await ctrl.NativeToolchainDiscovery.DiscoverAsync();
                string outDir = Path.Combine(temp, "out");

                // 3. Cold Native Compile (N=3)
                var coldCompileMs = new double[3];
                long peakCompilerWs = 0;
                long artifactBytes = 0;
                string? soPath = null;
                for (int i = 0; i < 3; i++)
                {
                    var r = await ctrl.NativeBuildVerifier.BuildAndVerifyFixtureAsync(
                        "native_qa_fixture", fixtureSrc, outDir, "x86_64", 21, forceRebuild: true);
                    Assert.True(r.Succeeded, r.ErrorMessage);
                    coldCompileMs[i] = r.CompileDurationMs;
                    peakCompilerWs = Math.Max(peakCompilerWs, r.CompilerPeakWorkingSetBytes);
                    artifactBytes = r.ArtifactSizeBytes;
                    soPath = r.OutputSharedLibraryPath;
                }

                // 4. Incremental Build Cache Hit (N=20)
                var incMs = new double[20];
                for (int i = 0; i < 20; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var r = await ctrl.NativeBuildVerifier.BuildAndVerifyFixtureAsync(
                        "native_qa_fixture", fixtureSrc, outDir, "x86_64", 21);
                    incMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.True(r.CacheHit);
                }

                // 5. ELF Metadata Parsing (N=100)
                Assert.NotNull(soPath);
                ElfMetadataReader.InspectFile(soPath!); // JIT warm
                var elfMs = new double[100];
                long elfAlloc0 = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var e = ElfMetadataReader.InspectFile(soPath!);
                    elfMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.Equal(ElfVerificationStatus.Valid, e.Status);
                }
                long elfAlloc = GC.GetAllocatedBytesForCurrentThread() - elfAlloc0;

                // 6. ABI Evaluation (N=100)
                var elfSample = ElfMetadataReader.InspectFile(soPath!);
                var img = new InstalledSystemImage("34", "google_apis", "x86_64", realSdk, true);
                var abiMs = new double[100];
                for (int i = 0; i < 100; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var a = NativeAbiCompatibilityEvaluator.Evaluate("x86_64", 21, inv, elfSample, img);
                    abiMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Assert.Equal(ElfVerificationStatus.Valid, a.Status);
                }

                // 7. Cleanup Latency
                var cleanRep = await ctrl.NativeBuildVerifier.BuildAndVerifyFixtureAsync(
                    "native_qa_fixture", fixtureSrc, outDir, "x86_64", 21, cleanupAfterVerify: true);

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();

                LogStats("ColdNdkDiscovery(N=10)", coldDiscMs);
                LogStats("WarmDiscoveryCache(N=100)", warmDiscMs);
                LogStats("ElfMetadataParse(N=100)", elfMs, $" | Alloc={elfAlloc} B");
                LogStats("AbiEvaluation(N=100)", abiMs);
                LogStats("ColdNativeCompile(N=3)", coldCompileMs,
                    $" | CompilerPeakWS={peakCompilerWs / 1024.0 / 1024.0:F2} MB | Artifact={artifactBytes} B");
                LogStats("IncrementalCacheBuild(N=20)", incMs);
                _output.WriteLine($"[L5-001 BENCH] CleanupLatency={cleanRep.CleanupDurationMs} ms | TestProcessWS={proc.WorkingSet64 / 1024.0 / 1024.0:F2} MB");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        private void LogStats(string label, double[] samples, string extra = "")
        {
            double[] s = samples.OrderBy(x => x).ToArray();
            double min = s[0];
            double med = s.Length % 2 == 0 ? (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2.0 : s[s.Length / 2];
            double p95 = s[Math.Min(s.Length - 1, (int)Math.Ceiling(0.95 * s.Length) - 1)];
            double max = s[^1];
            _output.WriteLine($"[L5-001 BENCH] {label}: Min={min:F3} | Med={med:F3} | P95={p95:F3} | Max={max:F3} ms{extra}");
        }

        private static void CopyDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string file in Directory.GetFiles(src))
                File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
            foreach (string dir in Directory.GetDirectories(src))
                CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
        }
    }
}
