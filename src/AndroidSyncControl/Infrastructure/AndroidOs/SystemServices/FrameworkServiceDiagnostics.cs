using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.SystemServices
{
    /// <summary>
    /// Handles bounded diagnostic event ring collection (O(1) ingestion, fixed capacity),
    /// service failure classification, and project-owned application lifecycle / permission manifest checks.
    /// </summary>
    public sealed class FrameworkServiceDiagnostics
    {
        public const int DefaultMaxDiagnosticEvents = 64;

        private readonly object _lock = new();
        private readonly ServiceDiagnosticEvent[] _ring;
        private int _head;
        private int _count;

        private bool _hasObservedLifecycle;
        private int _lifecycleTransitionCount;
        private AppLifecycleStage? _latestStage;
        private ServiceFailureCategory _latestFailure = ServiceFailureCategory.None;

        public int Capacity => _ring.Length;

        public FrameworkServiceDiagnostics(int capacity = DefaultMaxDiagnosticEvents)
        {
            if (capacity is < 8 or > 1024)
                throw new ArgumentOutOfRangeException(nameof(capacity), "Diagnostic ring capacity must be in [8..1024].");
            _ring = new ServiceDiagnosticEvent[capacity];
        }

        public void ResetRuntimeSession()
        {
            lock (_lock)
            {
                Array.Clear(_ring);
                _head = 0;
                _count = 0;
                _hasObservedLifecycle = false;
                _lifecycleTransitionCount = 0;
                _latestStage = null;
                _latestFailure = ServiceFailureCategory.None;
            }
        }

        /// <summary>
        /// Records a bounded runtime service diagnostic or lifecycle event in O(1) time and 0 B heap allocation.
        /// </summary>
        public void RecordEvent(in ServiceDiagnosticEvent ev)
        {
            lock (_lock)
            {
                _ring[_head] = ev;
                _head = (_head + 1) % _ring.Length;
                if (_count < _ring.Length) _count++;

                if (ev.LifecycleStage.HasValue)
                {
                    _hasObservedLifecycle = true;
                    _lifecycleTransitionCount++;
                    _latestStage = ev.LifecycleStage.Value;
                }

                if (ev.FailureCategory != ServiceFailureCategory.None)
                {
                    _latestFailure = ev.FailureCategory;
                }
            }
        }

        public IReadOnlyList<ServiceDiagnosticEvent> GetBoundedEventsSnapshot()
        {
            lock (_lock)
            {
                if (_count == 0) return Array.Empty<ServiceDiagnosticEvent>();
                var arr = new ServiceDiagnosticEvent[_count];
                int start = _count == _ring.Length ? _head : 0;
                for (int i = 0; i < _count; i++)
                    arr[i] = _ring[(start + i) % _ring.Length];
                return arr;
            }
        }

        public (bool HasObserved, int Count, AppLifecycleStage? LatestStage, ServiceFailureCategory LatestFailure) GetLifecycleStats()
        {
            lock (_lock)
                return (_hasObservedLifecycle, _lifecycleTransitionCount, _latestStage, _latestFailure);
        }

        /// <summary>
        /// Classifies Android system service / process failures from exit codes and diagnostic messages.
        /// Strictly separates ANR, Binder DeadObject, PermissionDenied, LMK kill, and StartupTimeout from generic crashes.
        /// </summary>
        public static ServiceFailureCategory ClassifyFailure(int? exitCode, string? diagnosticMessage)
        {
            if (!string.IsNullOrWhiteSpace(diagnosticMessage))
            {
                string msg = diagnosticMessage;
                if (msg.Contains("ANR", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("Application Not Responding", StringComparison.OrdinalIgnoreCase))
                    return ServiceFailureCategory.AnrTimeout;

                if (msg.Contains("DeadObjectException", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("Binder", StringComparison.OrdinalIgnoreCase) && msg.Contains("died", StringComparison.OrdinalIgnoreCase))
                    return ServiceFailureCategory.BinderDeadObject;

                if (msg.Contains("SecurityException", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
                    return ServiceFailureCategory.PermissionDenied;

                if (msg.Contains("lowmemorykiller", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("lmkd", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase))
                    return ServiceFailureCategory.LmkTerminated;

                if (msg.Contains("INSTALL_FAILED", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("PackageManager", StringComparison.OrdinalIgnoreCase))
                    return ServiceFailureCategory.PackageVerificationFailed;

                if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("timeout", StringComparison.OrdinalIgnoreCase))
                    return ServiceFailureCategory.StartupTimeout;
            }

            if (exitCode.HasValue)
            {
                // SIGKILL (137 / -9) commonly indicates LMK termination on Android
                if (exitCode.Value == 137) return ServiceFailureCategory.LmkTerminated;
                if (exitCode.Value != 0) return ServiceFailureCategory.UnhandledCrash;
            }

            return ServiceFailureCategory.None;
        }

        /// <summary>
        /// Inspects a project-owned QA fixture AndroidManifest.xml (read-only) to verify permission isolation
        /// (com.androidsynccontrol.qa.* namespace, allowBackup=false, exported=false on test components).
        /// </summary>
        public static AppLifecycleVerificationSummary ValidateProjectFixtureManifest(string? manifestPath, (bool HasObserved, int Count, AppLifecycleStage? LatestStage, ServiceFailureCategory LatestFailure) runtimeStats)
        {
            if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
            {
                return new AppLifecycleVerificationSummary(
                    SystemServiceStatus.Unknown,
                    ManifestIsolated: false,
                    LifecycleCleanupVerified: false,
                    ObservedLifecycleTransitions: runtimeStats.Count,
                    LatestStage: runtimeStats.LatestStage,
                    Summary: "No project fixture AndroidManifest.xml supplied; static lifecycle contract Unknown.");
            }

            try
            {
                var doc = XDocument.Load(manifestPath);
                var root = doc.Root;
                string? pkg = root?.Attribute("package")?.Value?.Trim();
                if (!BinderIpcValidationService.IsAuthorizedTargetService(pkg, out string nsReason))
                {
                    return new AppLifecycleVerificationSummary(
                        SystemServiceStatus.Blocked,
                        ManifestIsolated: false,
                        LifecycleCleanupVerified: false,
                        ObservedLifecycleTransitions: runtimeStats.Count,
                        LatestStage: runtimeStats.LatestStage,
                        Summary: nsReason);
                }

                XNamespace android = "http://schemas.android.com/apk/res/android";
                var app = root?.Element("application");
                bool backupDisabled = string.Equals(app?.Attribute(android + "allowBackup")?.Value, "false", StringComparison.OrdinalIgnoreCase);

                bool allComponentsNonExported = true;
                if (app is not null)
                {
                    foreach (var compName in new[] { "activity", "service", "receiver", "provider" })
                    {
                        foreach (var el in app.Elements(compName))
                        {
                            string? exp = el.Attribute(android + "exported")?.Value;
                            if (!string.Equals(exp, "false", StringComparison.OrdinalIgnoreCase))
                                allComponentsNonExported = false;
                        }
                    }
                }

                bool isolated = backupDisabled && allComponentsNonExported;
                bool cleanupObserved = runtimeStats.HasObserved && runtimeStats.LatestStage == AppLifecycleStage.Destroyed;
                return new AppLifecycleVerificationSummary(
                    Status: isolated ? SystemServiceStatus.ReadyStatic : SystemServiceStatus.Degraded,
                    ManifestIsolated: isolated,
                    LifecycleCleanupVerified: cleanupObserved,
                    ObservedLifecycleTransitions: runtimeStats.Count,
                    LatestStage: runtimeStats.LatestStage,
                    Summary: isolated
                        ? $"Project fixture '{pkg}' isolated (allowBackup=false, exported=false); live lifecycle transitions={runtimeStats.Count}."
                        : $"Project fixture '{pkg}' lacks strict allowBackup=false or exported=false component isolation.");
            }
            catch (Exception ex)
            {
                return new AppLifecycleVerificationSummary(
                    SystemServiceStatus.Failed,
                    ManifestIsolated: false,
                    LifecycleCleanupVerified: false,
                    ObservedLifecycleTransitions: runtimeStats.Count,
                    LatestStage: runtimeStats.LatestStage,
                    Summary: $"Failed parsing fixture manifest: {ex.Message}");
            }
        }
    }
}

