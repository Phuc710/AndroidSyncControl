using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs
{
    public sealed record ToolchainToolStatus(
        string ToolName,
        CapabilityState State,
        string? ExecutablePath,
        string? Version,
        string? Diagnostic);

    public sealed record AndroidBuildToolchainInventory(
        ToolchainToolStatus JdkJavac,
        ToolchainToolStatus Keytool,
        ToolchainToolStatus AndroidSdk,
        ToolchainToolStatus AndroidPlatformJar,
        ToolchainToolStatus BuildTools,
        ToolchainToolStatus AidlCompiler,
        ToolchainToolStatus ResourceCompilerAapt2,
        ToolchainToolStatus DexCompilerD8,
        ToolchainToolStatus ApkSigner,
        string? SelectedPlatformApi,
        string? SelectedBuildToolsVersion,
        bool CanCompileJavaAgainstAndroidJar,
        bool CanCompileAidl,
        bool CanPackageAndSignApk,
        IReadOnlyList<string> MissingDependencies,
        IReadOnlyList<string> RecommendedInstallCommands,
        DateTimeOffset CapturedAtUtc,
        ToolchainToolStatus? JdkJava = null,
        ToolchainToolStatus? ZipAlign = null,
        string? ResolvedJdkHome = null);
}

