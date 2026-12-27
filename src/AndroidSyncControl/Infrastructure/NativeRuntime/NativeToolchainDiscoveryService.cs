using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.NativeRuntime
{
    /// <summary>
    /// L5.1 — Official Android NDK &amp; Bundled LLVM Toolchain Discovery.
    /// Reuses <see cref="AndroidSdkDiscoveryService"/> (SSOT for SDK root resolution) and
    /// <see cref="HypervisorCapabilityService.RunProcessAsync"/>. Thread-safe, single-flight cached,
    /// version-aware, zero hardcoded paths.
    /// </summary>
    public sealed class NativeToolchainDiscoveryService : IDisposable
    {
        private static readonly Regex ClangVersionRegex = new(
            @"clang\s+version\s+(?<ver>\d+(?:\.\d+)*)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> _processRunner;
        private readonly Func<string, string?> _envReader;
        private readonly TimeSpan _cacheTtl;
        private readonly SemaphoreSlim _gate = new(1, 1);

        private NativeToolchainInventory? _cached;
        private string? _cachedNdkDirSignature;
        private DateTimeOffset _cachedAtUtc;
        private Task<NativeToolchainInventory>? _inFlight;
        private bool _disposed;

        public NativeToolchainDiscoveryService(
            AndroidSdkDiscoveryService sdkDiscovery,
            Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>>? processRunnerOverride = null,
            Func<string, string?>? envReaderOverride = null,
            TimeSpan? cacheTtl = null)
        {
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _processRunner = processRunnerOverride ?? HypervisorCapabilityService.RunProcessAsync;
            _envReader = envReaderOverride ?? Environment.GetEnvironmentVariable;
            _cacheTtl = cacheTtl ?? TimeSpan.FromMinutes(2);
        }

        public async Task<NativeToolchainInventory> DiscoverAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            Task<NativeToolchainInventory> task;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!forceRefresh && _cached is not null &&
                    (DateTimeOffset.UtcNow - _cachedAtUtc) < _cacheTtl &&
                    IsCacheVersionValid(_cached))
                {
                    return _cached;
                }

                if (_inFlight is not null && !_inFlight.IsCompleted)
                {
                    task = _inFlight;
                }
                else
                {
                    task = DiscoverInternalAsync(forceRefresh, ct);
                    _inFlight = task;
                }
            }
            finally
            {
                _gate.Release();
            }

            return await task.ConfigureAwait(false);
        }

        public void InvalidateCache()
        {
            if (_disposed) return;
            _gate.Wait();
            try
            {
                _cached = null;
                _cachedNdkDirSignature = null;
            }
            finally
            {
                _gate.Release();
            }
        }

        private bool IsCacheVersionValid(NativeToolchainInventory cached)
        {
            if (string.IsNullOrWhiteSpace(cached.SdkRootPath)) return false;
            string ndkParent = Path.Combine(cached.SdkRootPath, "ndk");
            string currentSig = Directory.Exists(ndkParent)
                ? string.Join("|", Directory.GetDirectories(ndkParent).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                : string.Empty;
            return string.Equals(currentSig, _cachedNdkDirSignature, StringComparison.OrdinalIgnoreCase);
        }

        private async Task<NativeToolchainInventory> DiscoverInternalAsync(bool forceRefresh, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var missing = new List<string>();
            var diags = new List<string>();
            var probeTimeout = TimeSpan.FromSeconds(5);

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
            if (sdkCaps.SdkState != CapabilityState.Available || string.IsNullOrWhiteSpace(sdkCaps.SdkRootPath))
            {
                missing.Add("Android SDK");
                diags.Add($"Android SDK unavailable ({sdkCaps.SdkResolutionSource}).");
                return BuildUnavailableInventory(sdkCaps, missing, diags, sw);
            }

            string sdkRoot = sdkCaps.SdkRootPath;
            string ndkParent = Path.Combine(sdkRoot, "ndk");
            var (ndkRoot, ndkVersion, ndkReleaseName, ndkProvenance) = ResolveHighestValidNdk(ndkParent);

            if (ndkRoot is null)
            {
                missing.Add("Android NDK (ndk/<version>)");
                diags.Add($"No valid NDK installation found under '{ndkParent}'.");
                return BuildUnavailableInventory(sdkCaps, missing, diags, sw);
            }

            string prebuiltRoot = Path.Combine(ndkRoot, "toolchains", "llvm", "prebuilt", "windows-x86_64");
            string llvmBinDir = Path.Combine(prebuiltRoot, "bin");
            string sysrootDir = Path.Combine(prebuiltRoot, "sysroot");
            string? resolvedSysroot = Directory.Exists(sysrootDir) ? sysrootDir : null;
            if (resolvedSysroot is null)
            {
                missing.Add("NDK LLVM sysroot");
                diags.Add($"Missing NDK sysroot directory: '{sysrootDir}'.");
            }

            var clangStatus = await ProbeClangAsync(Path.Combine(llvmBinDir, "clang.exe"), "NDK LLVM Clang", probeTimeout, ct).ConfigureAwait(false);
            var clangPpStatus = CheckLlvmBinary(Path.Combine(llvmBinDir, "clang++.exe"), "NDK LLVM Clang++", clangStatus.Version);
            var lldStatus = CheckLlvmBinary(Path.Combine(llvmBinDir, "ld.lld.exe"), "NDK LLD Linker", clangStatus.Version);
            var readElfStatus = CheckLlvmBinary(Path.Combine(llvmBinDir, "llvm-readelf.exe"), "llvm-readelf", clangStatus.Version);
            var objdumpStatus = CheckLlvmBinary(Path.Combine(llvmBinDir, "llvm-objdump.exe"), "llvm-objdump", clangStatus.Version);
            var nmStatus = CheckLlvmBinary(Path.Combine(llvmBinDir, "llvm-nm.exe"), "llvm-nm", clangStatus.Version);
            var stripStatus = CheckLlvmBinary(Path.Combine(llvmBinDir, "llvm-strip.exe"), "llvm-strip", clangStatus.Version);

            if (clangStatus.State != CapabilityState.Available) missing.Add("NDK bundled clang.exe");
            if (clangPpStatus.State != CapabilityState.Available) missing.Add("NDK bundled clang++.exe");
            if (lldStatus.State != CapabilityState.Available) missing.Add("NDK bundled ld.lld.exe");

            var supportedAbis = ReadSupportedAbis(Path.Combine(ndkRoot, "meta", "abis.json"), diags);
            var (minApi, maxApi) = ReadPlatformApiRange(Path.Combine(ndkRoot, "meta", "platforms.json"), diags);

            // Optional tools (never required for core NDK clang++ build)
            var cmakeStatus = FindOptionalSdkOrPathTool(sdkRoot, "cmake", "cmake.exe", "CMake (Optional)");
            var ninjaStatus = FindOptionalSdkOrPathTool(sdkRoot, "cmake", "ninja.exe", "Ninja (Optional)");
            var rustcStatus = FindOptionalPathTool("rustc.exe", "Rust Compiler (Optional)");

            bool canX64 = clangPpStatus.State == CapabilityState.Available &&
                          lldStatus.State == CapabilityState.Available &&
                          resolvedSysroot is not null &&
                          supportedAbis.Contains("x86_64", StringComparer.OrdinalIgnoreCase);

            sw.Stop();
            var inventory = new NativeToolchainInventory(
                SdkState: sdkCaps.SdkState,
                SdkRootPath: sdkRoot,
                SdkResolutionSource: sdkCaps.SdkResolutionSource,
                NdkState: CapabilityState.Available,
                NdkRootPath: ndkRoot,
                NdkVersion: ndkVersion,
                NdkReleaseName: ndkReleaseName,
                NdkProvenance: ndkProvenance,
                ClangCompiler: clangStatus,
                ClangPlusPlusCompiler: clangPpStatus,
                LinkerLld: lldStatus,
                SysrootPath: resolvedSysroot,
                LlvmReadElf: readElfStatus,
                LlvmObjdump: objdumpStatus,
                LlvmNm: nmStatus,
                LlvmStrip: stripStatus,
                CMake: cmakeStatus,
                Ninja: ninjaStatus,
                Rustc: rustcStatus,
                SupportedAbis: supportedAbis,
                MinApiLevel: minApi,
                MaxApiLevel: maxApi,
                CanCompileNativeX86_64: canX64,
                MissingDependencies: missing.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                Diagnostics: diags.AsReadOnly(),
                CapturedAtUtc: DateTimeOffset.UtcNow,
                DiscoveryDurationMs: sw.ElapsedMilliseconds);

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _cached = inventory;
                _cachedAtUtc = inventory.CapturedAtUtc;
                _cachedNdkDirSignature = Directory.Exists(ndkParent)
                    ? string.Join("|", Directory.GetDirectories(ndkParent).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    : string.Empty;
            }
            finally
            {
                _gate.Release();
            }

            return inventory;
        }

        private static (string? Root, string? Version, string? ReleaseName, string? Provenance) ResolveHighestValidNdk(string ndkParent)
        {
            if (!Directory.Exists(ndkParent))
                return (null, null, null, null);

            var candidates = Directory.GetDirectories(ndkParent)
                .Select(dir => new { Dir = dir, Name = Path.GetFileName(dir), Ver = ParseSafeVersion(Path.GetFileName(dir)) })
                .OrderByDescending(x => x.Ver)
                .ThenByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var c in candidates)
            {
                string srcProps = Path.Combine(c.Dir, "source.properties");
                if (!File.Exists(srcProps)) continue;

                string? pkgRev = null;
                string? relName = null;
                foreach (string line in File.ReadLines(srcProps))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line[..eq].Trim();
                    string v = line[(eq + 1)..].Trim();
                    if (k.Equals("Pkg.Revision", StringComparison.OrdinalIgnoreCase)) pkgRev = v;
                    else if (k.Equals("Pkg.ReleaseName", StringComparison.OrdinalIgnoreCase)) relName = v;
                }

                string provenance = File.Exists(Path.Combine(c.Dir, "meta", "abis.json"))
                    ? $"Official NDK source.properties ({pkgRev ?? c.Name}, {relName ?? "unknown"})"
                    : $"NDK directory ({c.Name}, meta/abis.json missing)";

                return (c.Dir, pkgRev ?? c.Name, relName, provenance);
            }

            return (null, null, null, null);
        }

        private async Task<ToolchainToolStatus> ProbeClangAsync(string exePath, string name, TimeSpan timeout, CancellationToken ct)
        {
            if (!File.Exists(exePath))
                return new ToolchainToolStatus(name, CapabilityState.Unavailable, null, null, $"Bundled binary not found: '{exePath}'.");

            var res = await _processRunner(exePath, "--version", timeout, ct).ConfigureAwait(false);
            string output = string.IsNullOrWhiteSpace(res.Stdout) ? res.Stderr : res.Stdout;
            var m = ClangVersionRegex.Match(output);
            string? ver = m.Success ? m.Groups["ver"].Value : null;

            bool ok = res.Status == ProcessExecutionStatus.Success && ver is not null;
            return new ToolchainToolStatus(
                name,
                ok ? CapabilityState.Available : CapabilityState.Unsupported,
                exePath,
                ver,
                ok ? null : $"Clang probe failed (status={res.Status}).");
        }

        private static ToolchainToolStatus CheckLlvmBinary(string exePath, string name, string? version) =>
            File.Exists(exePath)
                ? new ToolchainToolStatus(name, CapabilityState.Available, exePath, version, null)
                : new ToolchainToolStatus(name, CapabilityState.Unavailable, null, null, $"Missing NDK binary '{Path.GetFileName(exePath)}'.");

        private static IReadOnlyList<string> ReadSupportedAbis(string abisJsonPath, List<string> diags)
        {
            if (!File.Exists(abisJsonPath))
            {
                diags.Add("NDK meta/abis.json not found; using empty ABI list.");
                return Array.Empty<string>();
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(abisJsonPath));
                var abis = new List<string>();
                foreach (var prop in doc.RootElement.EnumerateObject())
                    abis.Add(prop.Name);
                return abis.AsReadOnly();
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                diags.Add($"Failed to parse NDK meta/abis.json: {ex.Message}");
                return Array.Empty<string>();
            }
        }

        private static (int MinApi, int MaxApi) ReadPlatformApiRange(string platformsJsonPath, List<string> diags)
        {
            if (!File.Exists(platformsJsonPath))
            {
                diags.Add("NDK meta/platforms.json not found.");
                return (0, 0);
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(platformsJsonPath));
                int min = doc.RootElement.TryGetProperty("min", out var minEl) && minEl.TryGetInt32(out int mn) ? mn : 0;
                int max = doc.RootElement.TryGetProperty("max", out var maxEl) && maxEl.TryGetInt32(out int mx) ? mx : 0;
                return (min, max);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                diags.Add($"Failed to parse NDK meta/platforms.json: {ex.Message}");
                return (0, 0);
            }
        }

        private ToolchainToolStatus FindOptionalSdkOrPathTool(string sdkRoot, string sdkSubdir, string exeName, string displayName)
        {
            string subRoot = Path.Combine(sdkRoot, sdkSubdir);
            if (Directory.Exists(subRoot))
            {
                foreach (string verDir in Directory.GetDirectories(subRoot).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string candidate = Path.Combine(verDir, "bin", exeName);
                    if (File.Exists(candidate))
                        return new ToolchainToolStatus(displayName, CapabilityState.Available, candidate, Path.GetFileName(verDir), null);
                }
            }

            return FindOptionalPathTool(exeName, displayName);
        }

        private ToolchainToolStatus FindOptionalPathTool(string exeName, string displayName)
        {
            string? pathEnv = _envReader("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = dir.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed)) continue;
                    string candidate = Path.Combine(trimmed, exeName);
                    if (File.Exists(candidate))
                        return new ToolchainToolStatus(displayName, CapabilityState.Available, candidate, null, null);
                }
            }

            return new ToolchainToolStatus(displayName, CapabilityState.Unavailable, null, null, $"{exeName} not installed (optional).");
        }

        private NativeToolchainInventory BuildUnavailableInventory(
            VirtualizationEngineCapabilities sdkCaps,
            List<string> missing,
            List<string> diags,
            Stopwatch sw)
        {
            sw.Stop();
            var unavail = static (string n) => new ToolchainToolStatus(n, CapabilityState.Unavailable, null, null, "NDK unavailable.");
            return new NativeToolchainInventory(
                SdkState: sdkCaps.SdkState,
                SdkRootPath: sdkCaps.SdkRootPath,
                SdkResolutionSource: sdkCaps.SdkResolutionSource,
                NdkState: CapabilityState.Unavailable,
                NdkRootPath: null,
                NdkVersion: null,
                NdkReleaseName: null,
                NdkProvenance: null,
                ClangCompiler: unavail("NDK LLVM Clang"),
                ClangPlusPlusCompiler: unavail("NDK LLVM Clang++"),
                LinkerLld: unavail("NDK LLD Linker"),
                SysrootPath: null,
                LlvmReadElf: unavail("llvm-readelf"),
                LlvmObjdump: unavail("llvm-objdump"),
                LlvmNm: unavail("llvm-nm"),
                LlvmStrip: unavail("llvm-strip"),
                CMake: unavail("CMake (Optional)"),
                Ninja: unavail("Ninja (Optional)"),
                Rustc: unavail("Rust Compiler (Optional)"),
                SupportedAbis: Array.Empty<string>(),
                MinApiLevel: 0,
                MaxApiLevel: 0,
                CanCompileNativeX86_64: false,
                MissingDependencies: missing.AsReadOnly(),
                Diagnostics: diags.AsReadOnly(),
                CapturedAtUtc: DateTimeOffset.UtcNow,
                DiscoveryDurationMs: sw.ElapsedMilliseconds);
        }

        private static Version ParseSafeVersion(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return new Version(0, 0);
            string[] parts = s.Split('-', '+')[0].Split('.');
            int[] nums = new int[Math.Min(4, parts.Length)];
            for (int i = 0; i < nums.Length; i++)
                int.TryParse(parts[i], out nums[i]);
            return nums.Length switch
            {
                >= 4 => new Version(nums[0], nums[1], nums[2], nums[3]),
                3 => new Version(nums[0], nums[1], nums[2]),
                2 => new Version(nums[0], nums[1]),
                1 => new Version(nums[0], 0),
                _ => new Version(0, 0),
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _gate.Dispose();
        }
    }
}

