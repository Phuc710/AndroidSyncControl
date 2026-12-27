using System;
using System.Collections.Generic;
using System.IO;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Jni
{
    /// <summary>
    /// L5.3 — Native Library Lifecycle Verifier.
    /// Reuses <see cref="ElfMetadataReader"/> and <see cref="NativeAbiCompatibilityEvaluator"/>
    /// and strictly distinguishes host-side verification from live Android Guest runtime load/execution.
    /// </summary>
    public static class NativeLibraryLifecycleVerifier
    {
        public static NativeLibraryLifecycleReport VerifyArtifact(
            string libraryName,
            string? libraryPath,
            string targetAbi,
            int targetApiLevel,
            NativeToolchainInventory toolchain,
            InstalledSystemImage? systemImage = null,
            bool packagedInApk = false)
        {
            var diags = new List<string>();
            if (string.IsNullOrWhiteSpace(libraryPath) || !File.Exists(libraryPath))
            {
                diags.Add($"Native library artifact missing: '{libraryPath ?? "<null>"}'.");
                return new NativeLibraryLifecycleReport(
                    NativeLibraryLifecycleState.NotBuilt,
                    libraryName,
                    libraryPath,
                    targetAbi,
                    null,
                    0,
                    null,
                    null,
                    false,
                    false,
                    false,
                    diags.AsReadOnly());
            }

            long size = new FileInfo(libraryPath).Length;
            string sha256 = SnapshotIntegrityManager.ComputeFileSha256(libraryPath);
            var elf = ElfMetadataReader.InspectFile(libraryPath);

            if (elf.Status != ElfVerificationStatus.Valid || !elf.IsValidSharedLibrary)
            {
                diags.AddRange(elf.Diagnostics);
                diags.Add($"ELF verification failed (status={elf.Status}, sharedLib={elf.IsValidSharedLibrary}).");
                return new NativeLibraryLifecycleReport(
                    NativeLibraryLifecycleState.Failed,
                    libraryName,
                    libraryPath,
                    targetAbi,
                    sha256,
                    size,
                    elf,
                    null,
                    false,
                    false,
                    false,
                    diags.AsReadOnly());
            }

            var abi = NativeAbiCompatibilityEvaluator.Evaluate(targetAbi, targetApiLevel, toolchain, elf, systemImage);
            if (abi.Status != ElfVerificationStatus.Valid)
            {
                diags.AddRange(abi.Findings);
                return new NativeLibraryLifecycleReport(
                    NativeLibraryLifecycleState.MetadataVerified,
                    libraryName,
                    libraryPath,
                    targetAbi,
                    sha256,
                    size,
                    elf,
                    abi,
                    false,
                    false,
                    false,
                    diags.AsReadOnly());
            }

            var state = packagedInApk
                ? NativeLibraryLifecycleState.Packaged
                : NativeLibraryLifecycleState.AbiCompatible;

            return new NativeLibraryLifecycleReport(
                LifecycleState: state,
                LibraryName: libraryName,
                LibraryPath: libraryPath,
                TargetAbi: targetAbi,
                ArtifactSha256: sha256,
                ArtifactSizeBytes: size,
                ElfVerification: elf,
                AbiCompatibility: abi,
                PackagedInApk: packagedInApk,
                RuntimeLoadVerified: false, // Host-side ELF/ABI verification never claims Guest dlopen/System.loadLibrary success
                ExecutionVerified: false,
                Diagnostics: diags.AsReadOnly());
        }
    }
}

