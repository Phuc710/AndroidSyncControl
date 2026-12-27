using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs
{
    /// <summary>
    /// Discovers JDK (javac, java, keytool) and official Android SDK platform/build-tools
    /// dynamically from real environment and installation paths (zero machine-specific hardcoding).
    /// </summary>
    internal sealed class ToolchainDiscovery
    {
        private const int MinimumSupportedJdkMajor = 11;

        private static readonly Regex JavacVersionRegex = new(@"javac\s+(?<ver>\d+(?:\.\d+)*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex JavaHomePropRegex = new(@"java\.home\s*=\s*(?<home>[^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> _processRunner;
        private readonly Func<string, string?> _envReader;

        public ToolchainDiscovery(
            AndroidSdkDiscoveryService sdkDiscovery,
            Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> processRunner,
            Func<string, string?> envReader)
        {
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
            _envReader = envReader ?? throw new ArgumentNullException(nameof(envReader));
        }

        public async Task<AndroidBuildToolchainInventory> DiscoverAsync(bool forceRefresh, CancellationToken ct)
        {
            var missing = new List<string>();
            var installCmds = new List<string>();
            var probeTimeout = TimeSpan.FromSeconds(5);

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
            var sdkTool = new ToolchainToolStatus(
                "AndroidSdk", sdkCaps.SdkState, sdkCaps.SdkRootPath, sdkCaps.SdkResolutionSource,
                sdkCaps.SdkState == CapabilityState.Available ? null : "Android SDK directory not found.");
            if (sdkCaps.SdkState != CapabilityState.Available)
                missing.Add("Android SDK");

            // Dynamic JDK home resolution: JAVA_HOME -> java -XshowSettings:properties -> PATH
            string? resolvedJdkHome = await ResolveRealJdkHomeAsync(probeTimeout, ct).ConfigureAwait(false);
            string? javacPath = ResolveExecutable("javac.exe", resolvedJdkHome);
            string? javaPath = ResolveExecutable("java.exe", resolvedJdkHome);
            string? keytoolPath = ResolveExecutable("keytool.exe", resolvedJdkHome);

            ToolchainToolStatus jdkStatus;
            if (javacPath is not null)
            {
                var res = await _processRunner(javacPath, "-version", probeTimeout, ct).ConfigureAwait(false);
                string rawOut = string.IsNullOrWhiteSpace(res.Stdout) ? res.Stderr : res.Stdout;
                var m = JavacVersionRegex.Match(rawOut);
                string? ver = m.Success ? m.Groups["ver"].Value : null;
                int major = ver is not null && int.TryParse(ver.Split('.')[0], out int maj) ? maj : 0;
                bool jdkCompatible = res.Status == ProcessExecutionStatus.Success && major >= MinimumSupportedJdkMajor;
                jdkStatus = new ToolchainToolStatus(
                    "JDK (javac)",
                    jdkCompatible ? CapabilityState.Available : CapabilityState.Unsupported,
                    javacPath,
                    ver,
                    jdkCompatible ? null : $"JDK version '{ver ?? "unknown"}' is below minimum supported JDK {MinimumSupportedJdkMajor}.");
                if (!jdkCompatible) missing.Add($"JDK >= {MinimumSupportedJdkMajor}");
            }
            else
            {
                jdkStatus = new ToolchainToolStatus("JDK (javac)", CapabilityState.Unavailable, null, null, "javac.exe not found in JAVA_HOME or PATH.");
                missing.Add("JDK >= 11 (javac)");
            }

            var javaStatus = javaPath is not null
                ? new ToolchainToolStatus("JDK (java)", CapabilityState.Available, javaPath, jdkStatus.Version, null)
                : new ToolchainToolStatus("JDK (java)", CapabilityState.Unavailable, null, null, "java.exe not found.");

            var keytoolStatus = keytoolPath is not null
                ? new ToolchainToolStatus("keytool", CapabilityState.Available, keytoolPath, jdkStatus.Version, null)
                : new ToolchainToolStatus("keytool", CapabilityState.Unavailable, null, null, "keytool.exe not found in JDK installation.");
            if (keytoolPath is null)
                missing.Add("keytool (JDK)");

            // Discover highest official Android platform android.jar
            var (selectedApi, platformJarPath) = DiscoverHighestPlatformJar(sdkCaps.SdkRootPath);
            var platformStatus = platformJarPath is not null
                ? new ToolchainToolStatus("AndroidPlatformJar", CapabilityState.Available, platformJarPath, $"android-{selectedApi}", null)
                : new ToolchainToolStatus("AndroidPlatformJar", CapabilityState.Unavailable, null, null, "No platforms/android-*/android.jar installed.");
            if (platformJarPath is null)
            {
                missing.Add("Android SDK Platform (android.jar)");
                installCmds.Add("sdkmanager \"platforms;android-34\"");
            }

            // Discover highest official Android SDK Build Tools
            var (selectedBtVer, btDir) = DiscoverHighestBuildTools(sdkCaps.SdkRootPath);
            var btStatus = btDir is not null
                ? new ToolchainToolStatus("AndroidSdkBuildTools", CapabilityState.Available, btDir, selectedBtVer, null)
                : new ToolchainToolStatus("AndroidSdkBuildTools", CapabilityState.Unavailable, null, null, "Android SDK build-tools missing.");

            var aidlStatus = CheckBuildTool(btDir, selectedBtVer, "AIDL Compiler", "aidl.exe");
            var aapt2Status = CheckBuildTool(btDir, selectedBtVer, "AAPT2 Resource Compiler", "aapt2.exe");
            // Prefer official lib/d8.jar & lib/apksigner.jar directly via java.exe for bounded -Xmx & direct PeakWorkingSet64
            var d8Status = CheckBuildTool(btDir, selectedBtVer, "D8 DEX Compiler", Path.Combine("lib", "d8.jar"), "d8.bat");
            var zipAlignStatus = CheckBuildTool(btDir, selectedBtVer, "ZipAlign", "zipalign.exe");
            var apksignerStatus = CheckBuildTool(btDir, selectedBtVer, "APK Signer", Path.Combine("lib", "apksigner.jar"), "apksigner.bat");

            if (btDir is null)
            {
                missing.Add("Android SDK Build Tools (aidl, aapt2, d8, zipalign, apksigner)");
                installCmds.Add($"sdkmanager \"build-tools;{(selectedApi ?? "34")}.0.0\"");
            }
            else
            {
                if (aidlStatus.State != CapabilityState.Available) missing.Add("aidl.exe");
                if (aapt2Status.State != CapabilityState.Available) missing.Add("aapt2.exe");
                if (d8Status.State != CapabilityState.Available) missing.Add("d8");
                if (apksignerStatus.State != CapabilityState.Available) missing.Add("apksigner");
            }

            bool canJava = jdkStatus.State == CapabilityState.Available && platformStatus.State == CapabilityState.Available;
            bool canAidl = aidlStatus.State == CapabilityState.Available;
            bool canPkg = canJava &&
                          aapt2Status.State == CapabilityState.Available &&
                          d8Status.State == CapabilityState.Available &&
                          apksignerStatus.State == CapabilityState.Available &&
                          keytoolStatus.State == CapabilityState.Available;

            return new AndroidBuildToolchainInventory(
                JdkJavac: jdkStatus,
                Keytool: keytoolStatus,
                AndroidSdk: sdkTool,
                AndroidPlatformJar: platformStatus,
                BuildTools: btStatus,
                AidlCompiler: aidlStatus,
                ResourceCompilerAapt2: aapt2Status,
                DexCompilerD8: d8Status,
                ApkSigner: apksignerStatus,
                SelectedPlatformApi: selectedApi,
                SelectedBuildToolsVersion: selectedBtVer,
                CanCompileJavaAgainstAndroidJar: canJava,
                CanCompileAidl: canAidl,
                CanPackageAndSignApk: canPkg,
                MissingDependencies: missing.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                RecommendedInstallCommands: installCmds.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                CapturedAtUtc: DateTimeOffset.UtcNow,
                JdkJava: javaStatus,
                ZipAlign: zipAlignStatus,
                ResolvedJdkHome: resolvedJdkHome);
        }

        private async Task<string?> ResolveRealJdkHomeAsync(TimeSpan probeTimeout, CancellationToken ct)
        {
            string? javaHomeEnv = _envReader("JAVA_HOME");
            if (!string.IsNullOrWhiteSpace(javaHomeEnv) && Directory.Exists(Path.Combine(javaHomeEnv, "bin")))
                return javaHomeEnv;

            string? javaOnPath = ResolveExecutable("java.exe", null);
            if (!string.IsNullOrWhiteSpace(javaOnPath))
            {
                var res = await _processRunner(javaOnPath, "-XshowSettings:properties -version", probeTimeout, ct).ConfigureAwait(false);
                string combined = res.Stderr + "\n" + res.Stdout;
                var m = JavaHomePropRegex.Match(combined);
                if (m.Success)
                {
                    string home = m.Groups["home"].Value.Trim();
                    if (Directory.Exists(Path.Combine(home, "bin")))
                        return home;
                }
            }

            return null;
        }

        private string? ResolveExecutable(string exeName, string? preferredHomeDir)
        {
            if (!string.IsNullOrWhiteSpace(preferredHomeDir))
            {
                string candidate = Path.Combine(preferredHomeDir, "bin", exeName);
                if (File.Exists(candidate)) return candidate;
            }

            string? pathEnv = _envReader("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    try
                    {
                        string candidate = Path.Combine(dir, exeName);
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch (ArgumentException) { }
                }
            }
            return null;
        }

        private static (string? SelectedApi, string? PlatformJarPath) DiscoverHighestPlatformJar(string? sdkRootPath)
        {
            if (string.IsNullOrWhiteSpace(sdkRootPath)) return (null, null);
            string platformsDir = Path.Combine(sdkRootPath, "platforms");
            if (!Directory.Exists(platformsDir)) return (null, null);

            var candidates = Directory.EnumerateDirectories(platformsDir, "android-*")
                .Select(d => new { ApiStr = Path.GetFileName(d)["android-".Length..], Jar = Path.Combine(d, "android.jar") })
                .Where(x => File.Exists(x.Jar))
                .OrderByDescending(x => int.TryParse(x.ApiStr, out int n) ? n : 0)
                .ToList();

            return candidates.Count > 0 ? (candidates[0].ApiStr, candidates[0].Jar) : (null, null);
        }

        private static (string? Version, string? Dir) DiscoverHighestBuildTools(string? sdkRootPath)
        {
            if (string.IsNullOrWhiteSpace(sdkRootPath)) return (null, null);
            string btRoot = Path.Combine(sdkRootPath, "build-tools");
            if (!Directory.Exists(btRoot)) return (null, null);

            var btDirs = Directory.EnumerateDirectories(btRoot)
                .Select(d => new { Dir = d, Name = Path.GetFileName(d), Ver = TryParseVersion(Path.GetFileName(d)) })
                .OrderByDescending(x => x.Ver)
                .ToList();

            return btDirs.Count > 0 ? (btDirs[0].Name, btDirs[0].Dir) : (null, null);
        }

        private static ToolchainToolStatus CheckBuildTool(string? btDir, string? selectedBtVer, string name, params string[] relPaths)
        {
            if (btDir is not null)
            {
                foreach (string rel in relPaths)
                {
                    string p = Path.Combine(btDir, rel);
                    if (File.Exists(p))
                        return new ToolchainToolStatus(name, CapabilityState.Available, p, selectedBtVer, null);
                }
            }
            return new ToolchainToolStatus(name, CapabilityState.Unavailable, null, null, $"{name} missing.");
        }

        private static Version TryParseVersion(string raw)
            => Version.TryParse(raw.Split('-')[0], out var v) ? v : new Version(0, 0);
    }
}

