using System;
using System.Collections.Generic;
using System.Linq;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.NativeRuntime
{
    /// <summary>
    /// L5.1 — Native ABI &amp; API Level Compatibility Evaluator.
    /// Cross-checks actual ELF binary architecture, declared ABI, NDK API range, and target system image ABI.
    /// Strictly separates cross-compilation capability from Guest native execution verification.
    /// </summary>
    public static class NativeAbiCompatibilityEvaluator
    {
        public static string? ResolveClangTargetTriple(string abi, int apiLevel)
        {
            if (apiLevel <= 0) return null;
            return abi?.Trim() switch
            {
                "x86_64" => $"x86_64-linux-android{apiLevel}",
                "arm64-v8a" => $"aarch64-linux-android{apiLevel}",
                "armeabi-v7a" => $"armv7a-linux-androideabi{apiLevel}",
                "x86" => $"i686-linux-android{apiLevel}",
                "riscv64" => $"riscv64-linux-android{apiLevel}",
                _ => null,
            };
        }

        public static NativeAbiCompatibilityReport Evaluate(
            string declaredAbi,
            int targetApiLevel,
            NativeToolchainInventory toolchain,
            ElfMetadataReport? elf = null,
            InstalledSystemImage? targetSystemImage = null)
        {
            var findings = new List<string>();
            bool apiSupported = toolchain.NdkState == CapabilityState.Available &&
                                toolchain.MinApiLevel > 0 &&
                                targetApiLevel >= toolchain.MinApiLevel &&
                                targetApiLevel <= toolchain.MaxApiLevel;

            if (!apiSupported)
            {
                findings.Add(toolchain.NdkState != CapabilityState.Available
                    ? "NDK toolchain unavailable."
                    : $"Target API level {targetApiLevel} is outside NDK supported range [{toolchain.MinApiLevel}..{toolchain.MaxApiLevel}].");
            }

            bool abiSupportedByNdk = toolchain.SupportedAbis.Contains(declaredAbi, StringComparer.OrdinalIgnoreCase);
            if (!abiSupportedByNdk)
                findings.Add($"Declared ABI '{declaredAbi}' is not supported by installed NDK.");

            bool canCompile = toolchain.ClangPlusPlusCompiler.State == CapabilityState.Available &&
                              toolchain.LinkerLld.State == CapabilityState.Available &&
                              toolchain.SysrootPath is not null &&
                              abiSupportedByNdk &&
                              apiSupported;

            string? actualAbi = elf?.MappedAbi;
            bool elfOk = true;
            if (elf is not null)
            {
                if (elf.Status != ElfVerificationStatus.Valid || !elf.IsValidSharedLibrary)
                {
                    elfOk = false;
                    findings.Add($"ELF verification failed: status={elf.Status}, sharedLib={elf.IsValidSharedLibrary}.");
                }
                else if (!string.Equals(actualAbi, declaredAbi, StringComparison.OrdinalIgnoreCase))
                {
                    elfOk = false;
                    findings.Add($"ABI mismatch: declared '{declaredAbi}' but ELF e_machine maps to '{actualAbi ?? "unknown"}'.");
                }
            }

            string? sysImgAbi = targetSystemImage?.Abi;
            int? sysImgApi = targetSystemImage is not null && int.TryParse(targetSystemImage.ApiLevel, out int parsedApi)
                ? parsedApi
                : null;

            bool compatibleWithImage = false;
            if (targetSystemImage is not null)
            {
                bool abiMatch = string.Equals(sysImgAbi, declaredAbi, StringComparison.OrdinalIgnoreCase);
                bool apiMatch = !sysImgApi.HasValue || targetApiLevel <= sysImgApi.Value;
                compatibleWithImage = abiMatch && apiMatch && elfOk;

                if (!abiMatch)
                {
                    findings.Add(
                        $"Target system image ABI is '{sysImgAbi}', which does not match '{declaredAbi}'. " +
                        "Cross-compilation capability does NOT imply native execution on this Guest image.");
                }
                else if (!apiMatch)
                {
                    findings.Add($"Binary target API {targetApiLevel} exceeds system image API {sysImgApi}.");
                }
            }
            else
            {
                findings.Add("No target system image provided; Guest ABI compatibility not evaluated.");
            }

            ElfVerificationStatus status;
            if (elf is not null && !elfOk)
                status = elf.Status == ElfVerificationStatus.Valid ? ElfVerificationStatus.Invalid : elf.Status;
            else if (!abiSupportedByNdk || !apiSupported)
                status = ElfVerificationStatus.Unsupported;
            else if (targetSystemImage is not null && !compatibleWithImage)
                status = ElfVerificationStatus.Unsupported;
            else if (canCompile && (elf is null || elfOk))
                status = ElfVerificationStatus.Valid;
            else
                status = ElfVerificationStatus.Unknown;

            return new NativeAbiCompatibilityReport(
                Status: status,
                DeclaredAbi: declaredAbi,
                ActualBinaryAbi: actualAbi,
                TargetApiLevel: targetApiLevel,
                NdkMinApi: toolchain.MinApiLevel,
                NdkMaxApi: toolchain.MaxApiLevel,
                SystemImageAbi: sysImgAbi,
                SystemImageApiLevel: sysImgApi,
                CanCompileForTargetAbi: canCompile,
                IsCompatibleWithSystemImage: compatibleWithImage,
                LiveExecutionVerified: false, // Host build/ELF verification never claims Guest runtime execution
                Findings: findings.AsReadOnly(),
                EvaluatedAtUtc: DateTimeOffset.UtcNow);
        }
    }
}

