using System;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.AndroidOs.Boot;
using AndroidSyncControl.Infrastructure.AndroidOs.Configuration;
using AndroidSyncControl.Infrastructure.AndroidOs.Diagnostics;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.AndroidOs.Performance;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemServices;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.NativeRuntime;
using AndroidSyncControl.Infrastructure.NativeRuntime.Art;
using AndroidSyncControl.Infrastructure.NativeRuntime.Hal;
using AndroidSyncControl.Infrastructure.NativeRuntime.Jni;
using AndroidSyncControl.Infrastructure.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization.SetupWizard;

namespace AndroidSyncControl.Infrastructure.Host
{
    /// <summary>
    /// Dedicated lazy composition &amp; deterministic disposal registry for L2–L4 services owned by
    /// <see cref="HostInfrastructureController"/>. Eliminates duplicated dependency construction inside
    /// the controller and enforces single-owner disposal order.
    /// </summary>
    internal sealed class ServiceCompositionRegistry : IDisposable
    {
        private readonly object _lock = new();
        private readonly HostInfrastructureController _controller;
        private readonly HypervisorCapabilityService _hypervisorService;
        private readonly AtomicConfigStore<HostInfrastructureConfig> _configStore;

        private AndroidSdkDiscoveryService? _sdkDiscovery;
        private AvdConfigurationService? _avdConfiguration;
        private HardwareAccelerationVerifier? _accelerationVerifier;
        private VirtualStorageService? _virtualStorage;
        private AdaptiveGraphicsService? _graphicsService;
        private RuntimeDiagnosticService? _diagnosticsEngine;
        private KernelImageVerificationService? _kernelVerifier;
        private DeviceDriverCompatibilityService? _driverCompatibility;
        private BinderIpcValidationService? _binderValidator;
        private GuestMemoryValidationService? _guestMemoryValidator;
        private GuestFilesystemCompatibilityService? _filesystemValidator;
        private KernelSecurityVerificationEngine? _securityEngine;
        private AndroidBuildToolchainService? _buildToolchain;
        private SystemImageCompatibilityService? _systemImageValidator;
        private AndroidBootVerificationService? _bootVerifier;
        private ApkInventoryService? _apkInventory;
        private DevelopmentToolDiscovery? _developmentTools;
        private SystemConfigurationService? _systemConfiguration;
        private AndroidSystemServicesService? _systemServices;
        private FrameworkPerformanceService? _frameworkPerformance;
        private NativeToolchainDiscoveryService? _nativeToolchainDiscovery;
        private NativeBuildVerificationService? _nativeBuildVerifier;
        private ArtRuntimeVerificationService? _artRuntimeVerifier;
        private JniVerificationService? _jniVerifier;
        private HalVerificationService? _halVerifier;
        private EmulatorSetupWizardService? _setupWizard;

        public bool IsAnyServiceInitialized
        {
            get
            {
                lock (_lock)
                {
                    return _sdkDiscovery is not null || _avdConfiguration is not null || _accelerationVerifier is not null ||
                           _virtualStorage is not null || _graphicsService is not null || _diagnosticsEngine is not null ||
                           _kernelVerifier is not null || _driverCompatibility is not null || _binderValidator is not null ||
                           _guestMemoryValidator is not null || _filesystemValidator is not null || _securityEngine is not null ||
                           _buildToolchain is not null || _systemImageValidator is not null || _bootVerifier is not null ||
                           _apkInventory is not null || _developmentTools is not null || _systemConfiguration is not null ||
                           _systemServices is not null || _frameworkPerformance is not null ||
                           _nativeToolchainDiscovery is not null || _nativeBuildVerifier is not null ||
                           _artRuntimeVerifier is not null || _jniVerifier is not null || _halVerifier is not null ||
                           _setupWizard is not null;
                }
            }
        }

        public ServiceCompositionRegistry(
            HostInfrastructureController controller,
            HypervisorCapabilityService hypervisorService,
            AtomicConfigStore<HostInfrastructureConfig> configStore)
        {
            _controller = controller ?? throw new ArgumentNullException(nameof(controller));
            _hypervisorService = hypervisorService ?? throw new ArgumentNullException(nameof(hypervisorService));
            _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        }

        public AndroidSdkDiscoveryService SdkDiscovery => GetOrThrow(() =>
            _sdkDiscovery ??= new AndroidSdkDiscoveryService(_controller.Config.VirtualizationPolicy, _hypervisorService, _controller));

        public AvdConfigurationService AvdConfiguration => GetOrThrow(() =>
            _avdConfiguration ??= new AvdConfigurationService(SdkDiscovery, _controller));

        public HardwareAccelerationVerifier AccelerationVerifier => GetOrThrow(() =>
            _accelerationVerifier ??= new HardwareAccelerationVerifier(_controller.Config.VirtualizationPolicy, _hypervisorService, SdkDiscovery, AvdConfiguration));

        public VirtualStorageService VirtualStorage => GetOrThrow(() =>
            _virtualStorage ??= new VirtualStorageService(_controller.StorageManager, SdkDiscovery, AvdConfiguration, _controller));

        public AdaptiveGraphicsService GraphicsService => GetOrThrow(() =>
            _graphicsService ??= new AdaptiveGraphicsService(_controller.Config.VirtualizationPolicy, _controller.Config.ResourcePolicy, _controller, AvdConfiguration));

        public KernelImageVerificationService KernelVerifier => GetOrThrow(() =>
            _kernelVerifier ??= new KernelImageVerificationService(_controller.StorageManager, SdkDiscovery, _controller));

        public DeviceDriverCompatibilityService DriverCompatibility => GetOrThrow(() =>
            _driverCompatibility ??= new DeviceDriverCompatibilityService(KernelVerifier, SdkDiscovery, GraphicsService, _controller));

        public BinderIpcValidationService BinderValidator => GetOrThrow(() =>
            _binderValidator ??= new BinderIpcValidationService(DriverCompatibility, SdkDiscovery, _controller));

        public GuestMemoryValidationService GuestMemoryValidator => GetOrThrow(() =>
            _guestMemoryValidator ??= new GuestMemoryValidationService(_controller, AvdConfiguration, KernelVerifier));

        public GuestFilesystemCompatibilityService FilesystemValidator => GetOrThrow(() =>
            _filesystemValidator ??= new GuestFilesystemCompatibilityService(_controller.StorageManager, DriverCompatibility, SdkDiscovery, _controller));

        public KernelSecurityVerificationEngine SecurityEngine => GetOrThrow(() =>
            _securityEngine ??= new KernelSecurityVerificationEngine(_controller.StorageManager, KernelVerifier, DriverCompatibility, FilesystemValidator, SdkDiscovery, _controller));

        public AndroidBuildToolchainService BuildToolchain => GetOrThrow(() =>
            _buildToolchain ??= new AndroidBuildToolchainService(SdkDiscovery, _controller.StorageManager, _controller));

        public SystemImageCompatibilityService SystemImageValidator => GetOrThrow(() =>
            _systemImageValidator ??= new SystemImageCompatibilityService(SdkDiscovery, KernelVerifier, DriverCompatibility, FilesystemValidator, _controller));

        public AndroidBootVerificationService BootVerifier => GetOrThrow(() =>
            _bootVerifier ??= new AndroidBootVerificationService(SystemImageValidator, _controller));

        public ApkInventoryService ApkInventory => GetOrThrow(() =>
            _apkInventory ??= new ApkInventoryService(BuildToolchain, _controller));

        public DevelopmentToolDiscovery DevelopmentTools => GetOrThrow(() =>
            _developmentTools ??= new DevelopmentToolDiscovery(_controller));

        public SystemConfigurationService SystemConfiguration => GetOrThrow(() =>
            _systemConfiguration ??= new SystemConfigurationService(_configStore, _controller));

        public AndroidSystemServicesService SystemServices => GetOrThrow(() =>
            _systemServices ??= new AndroidSystemServicesService(BinderValidator, GuestMemoryValidator, SystemImageValidator, ApkInventory, _controller));

        public FrameworkPerformanceService FrameworkPerformance => GetOrThrow(() =>
            _frameworkPerformance ??= new FrameworkPerformanceService(_controller, GuestMemoryValidator, GraphicsService));

        public NativeToolchainDiscoveryService NativeToolchainDiscovery => GetOrThrow(() =>
            _nativeToolchainDiscovery ??= new NativeToolchainDiscoveryService(SdkDiscovery));

        public NativeBuildVerificationService NativeBuildVerifier => GetOrThrow(() =>
            _nativeBuildVerifier ??= new NativeBuildVerificationService(NativeToolchainDiscovery, _controller));

        public ArtRuntimeVerificationService ArtRuntimeVerifier => GetOrThrow(() =>
            _artRuntimeVerifier ??= new ArtRuntimeVerificationService(BuildToolchain, SdkDiscovery, _controller));

        public JniVerificationService JniVerifier => GetOrThrow(() =>
            _jniVerifier ??= new JniVerificationService(NativeToolchainDiscovery, NativeBuildVerifier, BuildToolchain, SdkDiscovery, _controller));

        public HalVerificationService HalVerifier => GetOrThrow(() =>
            _halVerifier ??= new HalVerificationService(_controller, BinderValidator));

        public RuntimeDiagnosticService DiagnosticsEngine => GetOrThrow(() =>
            _diagnosticsEngine ??= new RuntimeDiagnosticService(
                _controller,
                SdkDiscovery,
                AvdConfiguration,
                AccelerationVerifier,
                VirtualStorage,
                GraphicsService,
                kernelVerifier: KernelVerifier,
                driverCompatibility: DriverCompatibility,
                binderValidator: BinderValidator,
                guestMemoryValidator: GuestMemoryValidator,
                filesystemValidator: FilesystemValidator,
                securityEngine: SecurityEngine,
                buildToolchain: BuildToolchain,
                systemImageValidator: SystemImageValidator,
                bootVerifier: BootVerifier,
                systemConfiguration: SystemConfiguration,
                systemServices: SystemServices,
                frameworkPerformance: FrameworkPerformance,
                nativeToolchainDiscovery: NativeToolchainDiscovery,
                artRuntimeVerifier: ArtRuntimeVerifier,
                jniVerifier: JniVerifier,
                halVerifier: HalVerifier));

        public EmulatorSetupWizardService SetupWizard => GetOrThrow(() =>
            _setupWizard ??= new EmulatorSetupWizardService(_controller));

        private T GetOrThrow<T>(Func<T> factory)
        {
            _controller.ThrowIfDisposed();
            lock (_lock)
            {
                _controller.ThrowIfDisposed();
                return factory();
            }
        }

        public void ResetAndDisposeAll()
        {
            IDisposable?[] toDispose;
            lock (_lock)
            {
                toDispose = new IDisposable?[]
                {
                    _setupWizard,
                    _halVerifier,
                    _jniVerifier,
                    _artRuntimeVerifier,
                    _nativeBuildVerifier,
                    _nativeToolchainDiscovery,
                    _frameworkPerformance,
                    _systemServices,
                    _systemConfiguration,
                    _developmentTools,
                    _apkInventory,
                    _bootVerifier,
                    _systemImageValidator,
                    _buildToolchain,
                    _securityEngine,
                    _filesystemValidator,
                    _guestMemoryValidator,
                    _binderValidator,
                    _driverCompatibility,
                    _kernelVerifier,
                    _diagnosticsEngine,
                    _graphicsService,
                    _virtualStorage,
                    _accelerationVerifier,
                    _sdkDiscovery,
                };
                _setupWizard = null;
                _halVerifier = null;
                _jniVerifier = null;
                _artRuntimeVerifier = null;
                _nativeBuildVerifier = null;
                _nativeToolchainDiscovery = null;
                _frameworkPerformance = null;
                _systemServices = null;
                _systemConfiguration = null;
                _developmentTools = null;
                _apkInventory = null;
                _bootVerifier = null;
                _systemImageValidator = null;
                _buildToolchain = null;
                _securityEngine = null;
                _filesystemValidator = null;
                _guestMemoryValidator = null;
                _binderValidator = null;
                _driverCompatibility = null;
                _kernelVerifier = null;
                _diagnosticsEngine = null;
                _graphicsService = null;
                _virtualStorage = null;
                _accelerationVerifier = null;
                _avdConfiguration = null;
                _sdkDiscovery = null;
            }

            foreach (var d in toDispose)
                d?.Dispose();
        }

        public void Dispose() => ResetAndDisposeAll();
    }
}

