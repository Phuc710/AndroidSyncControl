using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AndroidSyncControl.Infrastructure.Host.Storage;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Boot
{
    /// <summary>
    /// Bounded, streaming, read-only parser for Android init.rc configuration artifacts.
    /// Classifies imports, actions (event vs property triggers), services, and service dependencies
    /// while preserving declaration order and repeated triggers without reimplementing an init interpreter.
    /// </summary>
    public static class BootEvidenceReader
    {
        public const int MaxBoundedReadBytes = 128 * 1024;
        private const int MaxParsedEntries = 512;

        public static ParsedInitConfig ReadFromSystemImageOrExplicitPath(
            string systemImageDir,
            string? explicitInitRcPath = null,
            bool computeContentSha256 = false)
        {
            if (!string.IsNullOrWhiteSpace(explicitInitRcPath))
            {
                if (!File.Exists(explicitInitRcPath))
                {
                    return EmptyResult(
                        explicitInitRcPath,
                        InitArtifactAccessStatus.Missing,
                        $"Explicit init.rc artifact not found: '{explicitInitRcPath}'.");
                }
                return ParseInitRcFile(explicitInitRcPath, computeContentSha256);
            }

            if (string.IsNullOrWhiteSpace(systemImageDir) || !Directory.Exists(systemImageDir))
            {
                return EmptyResult(null, InitArtifactAccessStatus.Missing, "System image directory does not exist.");
            }

            // Check for loose init.rc in development/fixture directories
            string candidate = Path.Combine(systemImageDir, "init.rc");
            if (File.Exists(candidate))
                return ParseInitRcFile(candidate, computeContentSha256);

            // Official Android SDK system images pack init.rc inside ramdisk.img / system.img
            bool hasPackedPartitions = File.Exists(Path.Combine(systemImageDir, "ramdisk.img")) ||
                                       File.Exists(Path.Combine(systemImageDir, "system.img"));
            if (hasPackedPartitions)
            {
                return EmptyResult(
                    null,
                    InitArtifactAccessStatus.UnaccessibleInsidePartition,
                    "init.rc resides inside packed ramdisk.img/system.img partition and is not directly readable on host (status=Unknown/NotTested, not Missing).");
            }

            return EmptyResult(null, InitArtifactAccessStatus.Missing, "Neither init.rc nor packed ramdisk.img/system.img found.");
        }

        public static ParsedInitConfig ParseInitRcFile(string filePath, bool computeContentSha256 = false)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return EmptyResult(filePath, InitArtifactAccessStatus.Missing, "init.rc file does not exist.");

            var imports = new List<string>();
            var actions = new List<InitActionRecord>();
            var services = new List<InitServiceRecord>();
            var warnings = new List<string>();
            var seenTriggers = new HashSet<string>(StringComparer.Ordinal);

            bool truncated = false;
            int order = 0;

            // Active block state (0=none, 1=action, 2=service)
            int blockMode = 0;
            int currentOrder = 0;
            InitTriggerKind currentTriggerKind = InitTriggerKind.EventTrigger;
            string currentTriggerExpr = string.Empty;
            bool currentTriggerRepeated = false;
            List<string>? currentCommands = null;

            string currentSvcName = string.Empty;
            string currentSvcExec = string.Empty;
            string? currentSvcClass = null;
            List<string>? currentSvcDeps = null;
            bool currentSvcOneShot = false;
            bool currentSvcCritical = false;

            void FlushCurrentBlock()
            {
                if (blockMode == 1 && currentCommands is not null)
                {
                    actions.Add(new InitActionRecord(
                        currentOrder,
                        currentTriggerKind,
                        currentTriggerExpr,
                        currentCommands.AsReadOnly(),
                        currentTriggerRepeated));
                }
                else if (blockMode == 2 && currentSvcDeps is not null)
                {
                    services.Add(new InitServiceRecord(
                        currentOrder,
                        currentSvcName,
                        currentSvcExec,
                        currentSvcClass,
                        currentSvcDeps.AsReadOnly(),
                        currentSvcOneShot,
                        currentSvcCritical));
                }
                blockMode = 0;
                currentCommands = null;
                currentSvcDeps = null;
            }

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
                using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096);
                long bytesConsumed = 0;

                string? rawLine;
                while ((rawLine = reader.ReadLine()) is not null)
                {
                    bytesConsumed += Encoding.UTF8.GetByteCount(rawLine) + 1;
                    if (bytesConsumed > MaxBoundedReadBytes)
                    {
                        truncated = true;
                        warnings.Add($"init.rc exceeded bounded {MaxBoundedReadBytes / 1024} KB limit; remaining lines skipped safely.");
                        break;
                    }

                    string trimmed = rawLine.Trim();
                    if (trimmed.Length == 0 || trimmed[0] == '#')
                        continue;

                    bool isIndented = rawLine.Length > 0 && (rawLine[0] == ' ' || rawLine[0] == '\t');
                    if (!isIndented)
                    {
                        FlushCurrentBlock();
                        if (actions.Count + services.Count + imports.Count >= MaxParsedEntries)
                        {
                            truncated = true;
                            warnings.Add($"Parsed entry cap ({MaxParsedEntries}) reached.");
                            break;
                        }

                        if (trimmed.StartsWith("import ", StringComparison.Ordinal))
                        {
                            string target = trimmed["import ".Length..].Trim();
                            if (target.Length > 0) imports.Add(target);
                        }
                        else if (trimmed.StartsWith("on ", StringComparison.Ordinal))
                        {
                            string expr = trimmed["on ".Length..].Trim();
                            if (expr.Length == 0)
                            {
                                warnings.Add("Empty 'on' trigger encountered.");
                                continue;
                            }
                            bool repeated = !seenTriggers.Add(expr);
                            blockMode = 1;
                            currentOrder = ++order;
                            currentTriggerExpr = expr;
                            currentTriggerKind = expr.Contains("property:", StringComparison.Ordinal)
                                ? InitTriggerKind.PropertyTrigger
                                : InitTriggerKind.EventTrigger;
                            currentTriggerRepeated = repeated;
                            currentCommands = new List<string>();
                        }
                        else if (trimmed.StartsWith("service ", StringComparison.Ordinal))
                        {
                            var parts = trimmed.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length < 3)
                            {
                                warnings.Add($"Malformed service declaration: '{trimmed}'.");
                                continue;
                            }
                            blockMode = 2;
                            currentOrder = ++order;
                            currentSvcName = parts[1];
                            currentSvcExec = parts[2];
                            currentSvcClass = null;
                            currentSvcDeps = new List<string>();
                            currentSvcOneShot = false;
                            currentSvcCritical = false;
                        }
                    }
                    else if (blockMode == 1 && currentCommands is not null)
                    {
                        currentCommands.Add(trimmed);
                    }
                    else if (blockMode == 2 && currentSvcDeps is not null)
                    {
                        ParseServiceOption(trimmed, ref currentSvcClass, currentSvcDeps, ref currentSvcOneShot, ref currentSvcCritical);
                    }
                }

                FlushCurrentBlock();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return EmptyResult(filePath, InitArtifactAccessStatus.ParseError, $"I/O error reading init.rc: {ex.Message}");
            }

            string? sha256 = computeContentSha256 ? SnapshotIntegrityManager.ComputeFileSha256(filePath) : null;
            return new ParsedInitConfig(
                SourcePath: filePath,
                AccessStatus: truncated ? InitArtifactAccessStatus.Truncated : InitArtifactAccessStatus.Readable,
                Imports: imports.AsReadOnly(),
                Actions: actions.AsReadOnly(),
                Services: services.AsReadOnly(),
                Warnings: warnings.AsReadOnly(),
                ContentSha256: sha256);
        }

        private static void ParseServiceOption(
            string line,
            ref string? serviceClass,
            List<string> deps,
            ref bool oneShot,
            ref bool critical)
        {
            if (line.StartsWith("class ", StringComparison.Ordinal))
            {
                serviceClass = line["class ".Length..].Trim();
            }
            else if (string.Equals(line, "oneshot", StringComparison.Ordinal))
            {
                oneShot = true;
            }
            else if (string.Equals(line, "critical", StringComparison.Ordinal))
            {
                critical = true;
            }
            else if (line.StartsWith("requires ", StringComparison.Ordinal))
            {
                string dep = line["requires ".Length..].Trim();
                if (dep.Length > 0 && !deps.Contains(dep))
                    deps.Add(dep);
            }
            else if (line.StartsWith("onrestart restart ", StringComparison.Ordinal))
            {
                string dep = line["onrestart restart ".Length..].Trim();
                if (dep.Length > 0 && !deps.Contains(dep))
                    deps.Add(dep);
            }
        }

        private static ParsedInitConfig EmptyResult(string? path, InitArtifactAccessStatus status, string warning)
            => new(
                SourcePath: path,
                AccessStatus: status,
                Imports: Array.Empty<string>(),
                Actions: Array.Empty<InitActionRecord>(),
                Services: Array.Empty<InitServiceRecord>(),
                Warnings: new[] { warning },
                ContentSha256: null);
    }
}
