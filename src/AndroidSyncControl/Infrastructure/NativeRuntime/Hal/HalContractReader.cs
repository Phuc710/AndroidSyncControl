using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Hal
{
    /// <summary>
    /// L5.4 — Bounded, read-only HAL interface contract reader.
    /// Parses interface declarations from JSON manifests with size/entry caps,
    /// duplicate &amp; conflict detection, and zero binary execution.
    /// </summary>
    public static class HalContractReader
    {
        public const int MaxManifestBytes = 2 * 1024 * 1024;
        public const int MaxInterfaceEntries = 20_000;

        public static HalContractParseResult ParseJsonFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return new HalContractParseResult(
                    false, Array.Empty<HalInterfaceDeclaration>(),
                    Array.Empty<string>(), Array.Empty<string>(),
                    new[] { $"HAL manifest file not found: '{filePath}'." });
            }

            try
            {
                var fi = new FileInfo(filePath);
                if (fi.Length > MaxManifestBytes)
                {
                    return new HalContractParseResult(
                        false, Array.Empty<HalInterfaceDeclaration>(),
                        Array.Empty<string>(), Array.Empty<string>(),
                        new[] { $"HAL manifest exceeds {MaxManifestBytes} byte limit ({fi.Length} B)." });
                }

                return ParseJsonContent(File.ReadAllText(filePath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new HalContractParseResult(
                    false, Array.Empty<HalInterfaceDeclaration>(),
                    Array.Empty<string>(), Array.Empty<string>(),
                    new[] { $"Failed reading HAL manifest: {ex.Message}" });
            }
        }

        public static HalContractParseResult ParseJsonContent(string json)
        {
            var list = new List<HalInterfaceDeclaration>();
            var dupes = new List<string>();
            var conflicts = new List<string>();
            var errors = new List<string>();
            var seen = new Dictionary<string, HalInterfaceDeclaration>(StringComparer.Ordinal);

            if (string.IsNullOrWhiteSpace(json))
            {
                errors.Add("HAL contract JSON is empty.");
                return new HalContractParseResult(false, list, dupes, conflicts, errors);
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    errors.Add("HAL contract JSON root must be an array.");
                    return new HalContractParseResult(false, list, dupes, conflicts, errors);
                }

                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (list.Count >= MaxInterfaceEntries)
                    {
                        errors.Add($"HAL interface entry count exceeded cap ({MaxInterfaceEntries}).");
                        break;
                    }

                    string name = el.TryGetProperty("interfaceName", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    string ver = el.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? string.Empty : string.Empty;
                    string trStr = el.TryGetProperty("transport", out var tEl) ? tEl.GetString() ?? "Unknown" : "Unknown";
                    string part = el.TryGetProperty("partition", out var pEl) ? pEl.GetString() ?? "vendor" : "vendor";
                    bool readable = !el.TryGetProperty("partitionReadable", out var rEl) || rEl.GetBoolean();
                    bool isSim = el.TryGetProperty("isSimulated", out var sEl) && sEl.GetBoolean();

                    var transport = Enum.TryParse<HalTransportType>(trStr, ignoreCase: true, out var parsedTr)
                        ? parsedTr
                        : HalTransportType.Unknown;

                    var deps = new List<string>();
                    if (el.TryGetProperty("dependencies", out var dEl) && dEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var d in dEl.EnumerateArray())
                        {
                            string? depName = d.GetString();
                            if (!string.IsNullOrWhiteSpace(depName)) deps.Add(depName);
                        }
                    }

                    var decl = new HalInterfaceDeclaration(
                        name, ver, transport, deps.AsReadOnly(), part, readable,
                        isSim ? HalEvidenceOrigin.Simulated : HalEvidenceOrigin.StaticMetadata, isSim);

                    if (seen.TryGetValue(name, out var prev))
                    {
                        dupes.Add(name);
                        if (!string.Equals(prev.Version, decl.Version, StringComparison.Ordinal) ||
                            prev.Transport != decl.Transport)
                        {
                            conflicts.Add(name);
                        }
                        continue;
                    }

                    seen[name] = decl;
                    list.Add(decl);
                }
            }
            catch (JsonException ex)
            {
                errors.Add($"Invalid HAL contract JSON: {ex.Message}");
                return new HalContractParseResult(false, list, dupes, conflicts, errors);
            }

            return new HalContractParseResult(
                errors.Count == 0,
                list.AsReadOnly(),
                dupes.AsReadOnly(),
                conflicts.AsReadOnly(),
                errors.AsReadOnly());
        }
    }
}

