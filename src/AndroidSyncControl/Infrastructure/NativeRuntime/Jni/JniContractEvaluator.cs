using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Jni
{
    /// <summary>
    /// L5.3 — Pure, typed JNI contract evaluator for project-owned Java-native bridges.
    /// Validates method signatures, parameter/return types, buffer bounds, and expected contracts.
    /// </summary>
    public static class JniContractEvaluator
    {
        public const int AbsoluteMaxBufferBytes = 16 * 1024 * 1024;
        public const int AbsoluteMaxArrayElements = 65_536;

        private static readonly Regex JniSigRegex = new(
            @"^\((?<params>(?:\[*[ZBCSIJFD]|\[*L[^;]+;)*)\)(?<ret>V|\[*[ZBCSIJFD]|\[*L[^;]+;)$",
            RegexOptions.Compiled);

        public static JniContractDefinition CreateDefaultQaBridgeContract() =>
            new(
                ContractName: "AndroidQaNativeBridge",
                LibraryName: "native_qa_fixture",
                ContractAbiVersion: 1,
                MaxBufferBytes: 64 * 1024,
                Methods: new[]
                {
                    new JniMethodDescriptor(
                        "com.androidsynccontrol.qa.memory.NativeQaJniBridge",
                        "nativeGetContractAbiVersion",
                        "()I",
                        "Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeGetContractAbiVersion",
                        Array.Empty<string>(),
                        "I",
                        MaxArrayElements: 0),
                    new JniMethodDescriptor(
                        "com.androidsynccontrol.qa.memory.NativeQaJniBridge",
                        "nativeComputeChecksum",
                        "(JJ)I",
                        "Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeComputeChecksum",
                        new[] { "J", "J" },
                        "I",
                        MaxArrayElements: 0),
                    new JniMethodDescriptor(
                        "com.androidsynccontrol.qa.memory.NativeQaJniBridge",
                        "nativeAccumulateBounded",
                        "([I)J",
                        "Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeAccumulateBounded",
                        new[] { "[I" },
                        "J",
                        MaxArrayElements: 4096),
                    new JniMethodDescriptor(
                        "com.androidsynccontrol.qa.memory.NativeQaJniBridge",
                        "nativeAllocateOwnedBuffer",
                        "(I)J",
                        "Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeAllocateOwnedBuffer",
                        new[] { "I" },
                        "J",
                        MaxArrayElements: 0,
                        RequiresBufferOwnership: true),
                    new JniMethodDescriptor(
                        "com.androidsynccontrol.qa.memory.NativeQaJniBridge",
                        "nativeGetBufferCapacity",
                        "(J)I",
                        "Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeGetBufferCapacity",
                        new[] { "J" },
                        "I",
                        MaxArrayElements: 0,
                        RequiresBufferOwnership: true),
                    new JniMethodDescriptor(
                        "com.androidsynccontrol.qa.memory.NativeQaJniBridge",
                        "nativeReleaseOwnedBuffer",
                        "(J)V",
                        "Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeReleaseOwnedBuffer",
                        new[] { "J" },
                        "V",
                        MaxArrayElements: 0,
                        RequiresBufferOwnership: true),
                });

        public static JniContractEvaluationReport Evaluate(
            JniContractDefinition? candidate,
            JniContractDefinition? expectedBaseline = null)
        {
            var findings = new List<string>();
            var mismatches = new List<string>();

            if (candidate is null)
            {
                return new JniContractEvaluationReport(
                    JniContractStatus.Invalid, string.Empty, string.Empty, 0,
                    Array.Empty<string>(), new[] { "JNI contract definition is null." }, DateTimeOffset.UtcNow);
            }

            if (string.IsNullOrWhiteSpace(candidate.ContractName) ||
                string.IsNullOrWhiteSpace(candidate.LibraryName) ||
                candidate.ContractAbiVersion <= 0)
            {
                findings.Add("ContractName, LibraryName, and positive ContractAbiVersion are required.");
            }

            if (candidate.MaxBufferBytes <= 0 || candidate.MaxBufferBytes > AbsoluteMaxBufferBytes)
            {
                findings.Add($"MaxBufferBytes={candidate.MaxBufferBytes} exceeds allowed range (0, {AbsoluteMaxBufferBytes}].");
            }

            if (candidate.Methods is null || candidate.Methods.Count == 0)
            {
                findings.Add("JNI contract declares zero methods.");
                return new JniContractEvaluationReport(
                    JniContractStatus.Invalid, candidate.ContractName, candidate.LibraryName, 0,
                    mismatches.AsReadOnly(), findings.AsReadOnly(), DateTimeOffset.UtcNow);
            }

            int validCount = 0;
            foreach (var m in candidate.Methods)
            {
                if (!ValidateMethod(m, findings))
                    mismatches.Add($"{m.JavaClassName}.{m.MethodName}");
                else
                    validCount++;
            }

            if (expectedBaseline is not null)
            {
                if (candidate.ContractAbiVersion != expectedBaseline.ContractAbiVersion)
                    findings.Add($"Contract ABI version mismatch: expected {expectedBaseline.ContractAbiVersion}, got {candidate.ContractAbiVersion}.");

                var actualByKey = candidate.Methods.ToDictionary(x => x.MethodName, StringComparer.Ordinal);
                foreach (var exp in expectedBaseline.Methods)
                {
                    if (!actualByKey.TryGetValue(exp.MethodName, out var act))
                    {
                        mismatches.Add(exp.MethodName);
                        findings.Add($"Missing expected JNI method '{exp.MethodName}'.");
                        continue;
                    }

                    if (!string.Equals(act.ReturnType, exp.ReturnType, StringComparison.Ordinal))
                    {
                        mismatches.Add(exp.MethodName);
                        findings.Add($"Return type mismatch for '{exp.MethodName}': expected '{exp.ReturnType}', got '{act.ReturnType}'.");
                    }

                    if (!string.Equals(act.JniSignature, exp.JniSignature, StringComparison.Ordinal) ||
                        !act.ParameterTypes.SequenceEqual(exp.ParameterTypes, StringComparer.Ordinal))
                    {
                        mismatches.Add(exp.MethodName);
                        findings.Add($"Parameter/signature mismatch for '{exp.MethodName}': expected '{exp.JniSignature}', got '{act.JniSignature}'.");
                    }
                }
            }

            var status = findings.Count == 0 && mismatches.Count == 0
                ? JniContractStatus.Valid
                : JniContractStatus.Invalid;

            return new JniContractEvaluationReport(
                Status: status,
                ContractName: candidate.ContractName,
                LibraryName: candidate.LibraryName,
                ValidatedMethodCount: validCount,
                MissingOrMismatchedMethods: mismatches.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                Findings: findings.AsReadOnly(),
                EvaluatedAtUtc: DateTimeOffset.UtcNow);
        }

        private static bool ValidateMethod(JniMethodDescriptor m, List<string> findings)
        {
            if (string.IsNullOrWhiteSpace(m.JavaClassName) ||
                string.IsNullOrWhiteSpace(m.MethodName) ||
                string.IsNullOrWhiteSpace(m.NativeSymbolName))
            {
                findings.Add($"JNI method descriptor has empty class/method/symbol name ({m.MethodName}).");
                return false;
            }

            if (m.MaxArrayElements < 0 || m.MaxArrayElements > AbsoluteMaxArrayElements)
            {
                findings.Add($"Method '{m.MethodName}' MaxArrayElements={m.MaxArrayElements} exceeds limit {AbsoluteMaxArrayElements}.");
                return false;
            }

            var match = JniSigRegex.Match(m.JniSignature ?? string.Empty);
            if (!match.Success)
            {
                findings.Add($"Method '{m.MethodName}' has invalid JNI signature '{m.JniSignature}'.");
                return false;
            }

            string parsedRet = match.Groups["ret"].Value;
            if (!string.Equals(parsedRet, m.ReturnType, StringComparison.Ordinal))
            {
                findings.Add($"Method '{m.MethodName}' return type '{m.ReturnType}' mismatches signature return '{parsedRet}'.");
                return false;
            }

            string expectedSig = $"({string.Concat(m.ParameterTypes)}){m.ReturnType}";
            if (!string.Equals(expectedSig, m.JniSignature, StringComparison.Ordinal))
            {
                findings.Add($"Method '{m.MethodName}' parameter list mismatches JNI signature '{m.JniSignature}'.");
                return false;
            }

            return true;
        }
    }
}

