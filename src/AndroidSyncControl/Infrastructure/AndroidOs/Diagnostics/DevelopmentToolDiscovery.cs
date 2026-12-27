using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Diagnostics
{
    /// <summary>
    /// L4-003B — Development Network Diagnostics Tool Registry &amp; Discovery Service (ProxyPin).
    /// Performs dynamic path discovery (zero hardcoded Windows paths), version &amp; license inspection,
    /// Windows PE executable header validation, runtime dependency checks, optional streaming SHA-256,
    /// and strictly manual opt-in launch scoped exclusively to project-owned QA apps &amp; authorized dev environments.
    /// Never auto-launches external tools and never integrates certificate-pinning bypass or third-party scripts.
    /// </summary>
    public sealed class DevelopmentToolDiscovery : IDisposable
    {
        public const string ProxyPinToolId = "proxypin";
        private const int MaxPubspecReadBytes = 16 * 1024;
        private const int MaxPeHeaderReadBytes = 4096;

        private static readonly string[] RequiredProxyPinRuntimeDeps =
        {
            "flutter_windows.dll",
            "msvcp140.dll",
            "vcruntime140.dll",
            Path.Combine("data", "app.so"),
            Path.Combine("data", "icudtl.dat"),
        };

        private static readonly Regex PubspecVersionRegex = new(
            @"^\s*version\s*:\s*(?<ver>[^\r\n#]+)",
            RegexOptions.Multiline | RegexOptions.Compiled);

        private readonly HostInfrastructureController? _hostController;
        private readonly string? _configuredProxyPinRoot;
        private readonly Func<string, string?> _envReader;
        private readonly Func<string, string, int?> _manualProcessLauncher;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private volatile DevelopmentToolDescriptor? _cachedProxyPin;
        private string? _cachedKey;
        private bool _cachedWithSha;
        private int _discoveriesExecuted;
        private int _disposed;

        public int DiscoveriesExecuted => Volatile.Read(ref _discoveriesExecuted);

        public DevelopmentToolDiscovery(
            HostInfrastructureController? hostController = null,
            string? configuredProxyPinRoot = null,
            Func<string, string?>? envReaderOverride = null,
            Func<string, string, int?>? manualProcessLauncherOverride = null)
        {
            _hostController = hostController;
            _configuredProxyPinRoot = configuredProxyPinRoot;
            _envReader = envReaderOverride ?? Environment.GetEnvironmentVariable;
            _manualProcessLauncher = manualProcessLauncherOverride ?? DefaultLaunchManualProcess;
        }

        public void InvalidateCache()
        {
            _cachedProxyPin = null;
            _cachedKey = null;
            _cachedWithSha = false;
        }

        public async Task<DevelopmentToolDescriptor> DiscoverProxyPinAsync(
            string? rootOverride = null,
            bool computeIntegrityHash = false,
            bool forceRefresh = false,
            bool isBackgroundOperation = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var pressure = ObservePressureLevel();
            bool deferHash = isBackgroundOperation && pressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;
            bool effectiveSha = computeIntegrityHash && !deferHash;

            string? resolvedRoot = ResolveProxyPinRoot(rootOverride);
            string cacheKey = BuildCacheKey(resolvedRoot);

            var fast = _cachedProxyPin;
            if (!forceRefresh && fast is not null &&
                string.Equals(_cachedKey, cacheKey, StringComparison.OrdinalIgnoreCase) &&
                (!effectiveSha || _cachedWithSha))
            {
                return fast;
            }

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                resolvedRoot = ResolveProxyPinRoot(rootOverride);
                cacheKey = BuildCacheKey(resolvedRoot);
                var locked = _cachedProxyPin;
                if (!forceRefresh && locked is not null &&
                    string.Equals(_cachedKey, cacheKey, StringComparison.OrdinalIgnoreCase) &&
                    (!effectiveSha || _cachedWithSha))
                {
                    return locked;
                }

                Interlocked.Increment(ref _discoveriesExecuted);
                var descriptor = await Task.Run(() => InspectProxyPinDirectory(resolvedRoot, effectiveSha, deferHash && computeIntegrityHash), ct).ConfigureAwait(false);

                _cachedProxyPin = descriptor;
                _cachedKey = cacheKey;
                _cachedWithSha = effectiveSha;
                return descriptor;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        /// <summary>
        /// Strictly manual user-initiated launch for registered development diagnostics tools.
        /// Validates executable integrity, dependencies, and host pressure before launching.
        /// </summary>
        public async Task<ManualToolLaunchResult> TryLaunchToolManualAsync(
            string toolId,
            string? rootOverride = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (!string.Equals(toolId, ProxyPinToolId, StringComparison.OrdinalIgnoreCase))
            {
                var unknown = new DevelopmentToolDescriptor(
                    toolId, toolId, "Unknown", null, null, null, null, null, false,
                    DevelopmentToolAvailability.NotInstalled, Array.Empty<string>(), Array.Empty<string>(),
                    DevelopmentToolScopePolicy.AuthorizedQaAndDevOnly, false, Array.Empty<string>(),
                    new[] { $"Development tool '{toolId}' is not registered." }, DateTimeOffset.UtcNow);
                return new ManualToolLaunchResult(false, null, $"Unknown development tool '{toolId}'.", unknown);
            }

            var tool = await DiscoverProxyPinAsync(rootOverride: rootOverride, computeIntegrityHash: false, forceRefresh: false, ct: ct).ConfigureAwait(false);
            var pressure = ObservePressureLevel();

            if (pressure == MemoryPressureLevel.Critical)
            {
                return new ManualToolLaunchResult(false, null, "Manual launch refused under Critical host memory pressure; free RAM before starting external tools.", tool);
            }

            if (tool.Availability != DevelopmentToolAvailability.Available ||
                !tool.PeHeaderValid ||
                string.IsNullOrWhiteSpace(tool.ExecutablePath))
            {
                return new ManualToolLaunchResult(false, null, $"Cannot launch ProxyPin ({tool.Availability}): {string.Join("; ", tool.Errors)}", tool);
            }

            string workDir = Path.GetDirectoryName(tool.ExecutablePath) ?? tool.ToolRootPath!;
            int? pid = _manualProcessLauncher(tool.ExecutablePath, workDir);
            bool started = pid.HasValue;

            _hostController?.Diagnostics.TryRecord(
                started ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
                "DevelopmentToolDiscovery",
                "ManualLaunch",
                started
                    ? $"Manually launched ProxyPin v{tool.Version ?? "?"} (PID={pid}) for authorized QA/dev diagnostics."
                    : "Manual ProxyPin launch failed to obtain process handle.",
                errorCategory: "DevelopmentTools");

            return new ManualToolLaunchResult(
                started,
                pid,
                started
                    ? $"ProxyPin v{tool.Version ?? "?"} started manually (PID={pid}) — scoped to project QA & authorized dev testing."
                    : "Failed to start ProxyPin executable.",
                tool);
        }

        /// <summary>
        /// Validates Windows PE executable header (DOS "MZ" + e_lfanew -> "PE\0\0") using a bounded 4 KB read.
        /// </summary>
        public static bool ValidateWindowsPeHeader(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;
            try
            {
                byte[] buf = new byte[MaxPeHeaderReadBytes];
                using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
                int read = fs.Read(buf, 0, buf.Length);
                if (read < 64 || buf[0] != (byte)'M' || buf[1] != (byte)'Z')
                    return false;

                int peOffset = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0x3C, 4));
                if (peOffset < 0 || peOffset + 4 > read)
                    return false;

                return buf[peOffset] == (byte)'P' &&
                       buf[peOffset + 1] == (byte)'E' &&
                       buf[peOffset + 2] == 0 &&
                       buf[peOffset + 3] == 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private DevelopmentToolDescriptor InspectProxyPinDirectory(string? rootDir, bool computeSha256, bool hashDeferred)
        {
            var warnings = new List<string>();
            var errors = new List<string>();
            if (hashDeferred)
                warnings.Add("Executable SHA-256 verification deferred under High/Critical memory pressure.");

            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            {
                errors.Add("ProxyPin directory not found under configured path, PROXYPIN_HOME, or workspace tools/proxypin.");
                return new DevelopmentToolDescriptor(
                    ProxyPinToolId, "ProxyPin", "Unknown", null, rootDir, null, null, null, false,
                    DevelopmentToolAvailability.NotInstalled, Array.Empty<string>(), RequiredProxyPinRuntimeDeps,
                    DevelopmentToolScopePolicy.AuthorizedQaAndDevOnly, AutoLaunchPermitted: false,
                    warnings.AsReadOnly(), errors.AsReadOnly(), DateTimeOffset.UtcNow);
            }

            string? version = ParsePubspecVersion(Path.Combine(rootDir, "pubspec.yaml"));
            string license = DetectLicense(Path.Combine(rootDir, "LICENSE"));

            // Locate ProxyPin.exe dynamically under bin-win/ProxyPin/, bin-win/, or root
            string? exePath = ResolveProxyPinExecutablePath(rootDir);

            if (exePath is null)
            {
                errors.Add($"ProxyPin.exe not found in '{Path.Combine(rootDir, "bin-win")}' or '{rootDir}'.");
                return new DevelopmentToolDescriptor(
                    ProxyPinToolId, "ProxyPin", license, version, rootDir, null, null, null, false,
                    DevelopmentToolAvailability.NotInstalled, Array.Empty<string>(), RequiredProxyPinRuntimeDeps,
                    DevelopmentToolScopePolicy.AuthorizedQaAndDevOnly, AutoLaunchPermitted: false,
                    warnings.AsReadOnly(), errors.AsReadOnly(), DateTimeOffset.UtcNow);
            }

            var exeInfo = new FileInfo(exePath);
            bool peValid = ValidateWindowsPeHeader(exePath);
            string exeDir = Path.GetDirectoryName(exePath)!;

            var presentDeps = new List<string>(RequiredProxyPinRuntimeDeps.Length + 1);
            var missingDeps = new List<string>();
            foreach (string dep in RequiredProxyPinRuntimeDeps)
            {
                if (File.Exists(Path.Combine(exeDir, dep))) presentDeps.Add(dep);
                else missingDeps.Add(dep);
            }
            string assetsDir = Path.Combine(exeDir, "data", "flutter_assets");
            if (Directory.Exists(assetsDir)) presentDeps.Add(Path.Combine("data", "flutter_assets"));
            else missingDeps.Add(Path.Combine("data", "flutter_assets"));

            string? sha256 = computeSha256 ? SnapshotIntegrityManager.ComputeFileSha256(exePath) : null;

            DevelopmentToolAvailability availability;
            if (!peValid)
            {
                availability = DevelopmentToolAvailability.InvalidExecutable;
                errors.Add($"'{exePath}' failed Windows PE executable header validation (not a valid Win32/x64 PE binary).");
            }
            else if (missingDeps.Count > 0)
            {
                availability = DevelopmentToolAvailability.DegradedMissingDependency;
                warnings.Add($"ProxyPin runtime dependencies missing: {string.Join(", ", missingDeps)}.");
            }
            else
            {
                availability = DevelopmentToolAvailability.Available;
            }

            return new DevelopmentToolDescriptor(
                ProxyPinToolId,
                "ProxyPin",
                license,
                version,
                rootDir,
                exePath,
                exeInfo.Length,
                sha256,
                peValid,
                availability,
                presentDeps.AsReadOnly(),
                missingDeps.AsReadOnly(),
                DevelopmentToolScopePolicy.AuthorizedQaAndDevOnly,
                AutoLaunchPermitted: false,
                warnings.AsReadOnly(),
                errors.AsReadOnly(),
                DateTimeOffset.UtcNow);
        }

        private string? ResolveProxyPinRoot(string? rootOverride)
        {
            if (!string.IsNullOrWhiteSpace(rootOverride))
                return Path.GetFullPath(rootOverride);
            if (!string.IsNullOrWhiteSpace(_configuredProxyPinRoot))
                return Path.GetFullPath(_configuredProxyPinRoot);

            string? envRoot = _envReader("PROXYPIN_HOME");
            if (!string.IsNullOrWhiteSpace(envRoot) && Directory.Exists(envRoot))
                return Path.GetFullPath(envRoot);

            foreach (string start in new[] { Directory.GetCurrentDirectory(), AppPaths.AppDir })
            {
                string? found = ApkInventoryService.WalkUpForFolder(start, Path.Combine("tools", "proxypin"), maxLevels: 6);
                if (found is not null) return found;
            }
            return null;
        }

        private static string? ResolveProxyPinExecutablePath(string rootDir)
        {
            string[] candidates =
            {
                Path.Combine(rootDir, "bin-win", "ProxyPin", "ProxyPin.exe"),
                Path.Combine(rootDir, "bin-win", "ProxyPin.exe"),
                Path.Combine(rootDir, "ProxyPin.exe"),
            };
            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return null;
        }

        private static string BuildCacheKey(string? rootDir)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return "none";
            string? exe = ResolveProxyPinExecutablePath(rootDir);
            string exeSig = exe is not null && File.Exists(exe) ? $"{new FileInfo(exe).Length}:{File.GetLastWriteTimeUtc(exe).Ticks}" : "noexe";
            string pub = Path.Combine(rootDir, "pubspec.yaml");
            string pubSig = File.Exists(pub) ? $"{File.GetLastWriteTimeUtc(pub).Ticks}" : "nopub";
            return $"{rootDir}|{exeSig}|{pubSig}";
        }

        private static string? ParsePubspecVersion(string pubspecPath)
        {
            if (!File.Exists(pubspecPath)) return null;
            try
            {
                using var fs = new FileStream(pubspecPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
                int toRead = (int)Math.Min(fs.Length, MaxPubspecReadBytes);
                byte[] buf = new byte[toRead];
                int read = fs.Read(buf, 0, toRead);
                string text = Encoding.UTF8.GetString(buf, 0, read);
                var m = PubspecVersionRegex.Match(text);
                return m.Success ? m.Groups["ver"].Value.Trim() : null;
            }
            catch (IOException) { return null; }
        }

        private static string DetectLicense(string licensePath)
        {
            if (!File.Exists(licensePath)) return "Unknown";
            try
            {
                using var fs = new FileStream(licensePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024, FileOptions.SequentialScan);
                byte[] buf = new byte[512];
                int read = fs.Read(buf, 0, buf.Length);
                string head = Encoding.UTF8.GetString(buf, 0, read);
                if (head.Contains("Apache License", StringComparison.OrdinalIgnoreCase) && head.Contains("2.0", StringComparison.Ordinal))
                    return "Apache-2.0";
                if (head.Contains("MIT License", StringComparison.OrdinalIgnoreCase))
                    return "MIT";
                return "Custom/Declared";
            }
            catch (IOException) { return "Unknown"; }
        }

        private static int? DefaultLaunchManualProcess(string exePath, string workDir)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = workDir,
                UseShellExecute = true,
            };
            var proc = Process.Start(psi);
            return proc?.Id;
        }

        private MemoryPressureLevel ObservePressureLevel()
            => _hostController?.GetStatusSnapshot().LastResourceAdmission?.MemoryPressure ?? MemoryPressureLevel.Normal;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
            InvalidateCache();
        }
    }
}

