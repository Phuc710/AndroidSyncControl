using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AndroidSyncControl.Infrastructure.Host.Storage;

namespace AndroidSyncControl.Infrastructure.Host.Configuration
{
    public enum ConfigRecoveryStatus
    {
        LoadedPrimary = 0,
        MigratedFromLegacy = 1,
        RecoveredFromBackup = 2,
        NotFound = 3,
        FailedCorruptedNoValidBackup = 4,
        FailedIoOrLocked = 5,
    }

    public sealed record ConfigLoadResult<T>(
        ConfigRecoveryStatus Status,
        T? Value,
        long Generation,
        string Message) where T : class;

    /// <summary>
    /// L1.10 — Single-File Transactional Atomic Configuration Store (SSOT).
    /// Eliminates the 2-file JSON/checksum transaction gap by committing payload, generation,
    /// schemaVersion, and payloadSha256 together inside a single atomic envelope file,
    /// with backward-compatible legacy migration, last-known-good backup, and verified crash recovery.
    /// </summary>
    public sealed class AtomicConfigStore<T> where T : class
    {
        private const int CurrentEnvelopeVersion = 2;

        private sealed record ConfigEnvelope(
            int EnvelopeVersion,
            int SchemaVersion,
            long Generation,
            DateTimeOffset UpdatedAtUtc,
            string PayloadSha256,
            T Payload);

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
        };

        private static readonly JsonSerializerOptions CanonicalOpts = new()
        {
            WriteIndented = false,
            PropertyNameCaseInsensitive = true,
        };

        private readonly object _sync = new();
        private readonly int _expectedSchemaVersion;
        private long _generation;

        public string ConfigPath { get; }
        public string ChecksumPath => ConfigPath + ".sha256";
        public string BackupPath => ConfigPath + ".bak";
        public long CurrentGeneration { get { lock (_sync) return _generation; } }

        public AtomicConfigStore(string configPath, int expectedSchemaVersion = 1)
        {
            ConfigPath = Path.GetFullPath(configPath);
            _expectedSchemaVersion = Math.Max(1, expectedSchemaVersion);
        }

        public void Save(T value)
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_sync)
            {
                // Preserve last-known-good primary into .bak only if current primary is verified intact
                if (File.Exists(ConfigPath) && TryReadVerifiedEnvelope(ConfigPath, out var existingEnv) && existingEnv is not null)
                {
                    _generation = Math.Max(_generation, existingEnv.Generation);
                    SnapshotIntegrityManager.WriteAllTextAtomic(BackupPath, File.ReadAllText(ConfigPath));
                }

                long nextGen = _generation + 1;
                string payloadJson = JsonSerializer.Serialize(value, CanonicalOpts);
                string payloadHash = ComputeStringSha256(payloadJson);

                var envelope = new ConfigEnvelope(
                    EnvelopeVersion: CurrentEnvelopeVersion,
                    SchemaVersion: _expectedSchemaVersion,
                    Generation: nextGen,
                    UpdatedAtUtc: DateTimeOffset.UtcNow,
                    PayloadSha256: payloadHash,
                    Payload: value);

                string envelopeJson = JsonSerializer.Serialize(envelope, JsonOpts);
                SnapshotIntegrityManager.WriteAllTextAtomic(ConfigPath, envelopeJson);

                // Keep sidecar .sha256 updated for external tooling backward compatibility
                string fileHash = SnapshotIntegrityManager.ComputeFileSha256(ConfigPath);
                SnapshotIntegrityManager.WriteAllTextAtomic(ChecksumPath, fileHash);
                _generation = nextGen;
            }
        }

        public bool VerifyIntegrity()
        {
            lock (_sync)
            {
                if (!File.Exists(ConfigPath)) return false;
                if (!TryReadVerifiedEnvelope(ConfigPath, out _)) return false;

                if (File.Exists(ChecksumPath))
                {
                    string expected = File.ReadAllText(ChecksumPath).Trim();
                    string actual = SnapshotIntegrityManager.ComputeFileSha256(ConfigPath);
                    if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
        }

        public T? Load(bool requireValidChecksum = true)
        {
            lock (_sync)
            {
                if (!File.Exists(ConfigPath)) return null;

                if (TryReadVerifiedEnvelope(ConfigPath, out var env) && env is not null)
                {
                    if (requireValidChecksum && File.Exists(ChecksumPath))
                    {
                        string expected = File.ReadAllText(ChecksumPath).Trim();
                        string actual = SnapshotIntegrityManager.ComputeFileSha256(ConfigPath);
                        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"Configuration checksum mismatch for '{ConfigPath}'.");
                    }
                    _generation = Math.Max(_generation, env.Generation);
                    return env.Payload;
                }

                if (requireValidChecksum)
                    throw new InvalidDataException($"Configuration envelope integrity verification failed for '{ConfigPath}'.");

                return JsonSerializer.Deserialize<T>(File.ReadAllText(ConfigPath), JsonOpts);
            }
        }

        /// <summary>
        /// Crash-safe loader with explicit recovery status:
        /// 1) Loads verified Envelope v2 primary (heals stale sidecar if envelope itself is cryptographically valid).
        /// 2) Migrates valid legacy raw-JSON config atomically to Envelope v2.
        /// 3) Recovers from verified last-known-good .bak if primary is missing/corrupted.
        /// 4) Never overwrites ambiguous/corrupted data when backup is also invalid.
        /// </summary>
        public ConfigLoadResult<T> LoadWithRecovery()
        {
            lock (_sync)
            {
                try
                {
                    if (File.Exists(ConfigPath))
                    {
                        // Path A: Valid single-file Envelope v2 (immune to 2-file sidecar crash gap!)
                        if (TryReadVerifiedEnvelope(ConfigPath, out var env) && env is not null)
                        {
                            _generation = Math.Max(_generation, env.Generation);
                            // Heal stale/missing .sha256 sidecar if controller crashed between primary commit and sidecar write
                            string actualHash = SnapshotIntegrityManager.ComputeFileSha256(ConfigPath);
                            if (!File.Exists(ChecksumPath) ||
                                !string.Equals(File.ReadAllText(ChecksumPath).Trim(), actualHash, StringComparison.OrdinalIgnoreCase))
                            {
                                SnapshotIntegrityManager.WriteAllTextAtomic(ChecksumPath, actualHash);
                            }
                            return new ConfigLoadResult<T>(ConfigRecoveryStatus.LoadedPrimary, env.Payload, env.Generation, "Loaded verified Envelope v2 configuration.");
                        }

                        // Path B: Backward-compatible migration from legacy raw JSON (only when no sidecar tampering exists)
                        if (!File.Exists(ChecksumPath) && TryReadLegacyRaw(ConfigPath, out var legacyVal) && legacyVal is not null)
                        {
                            Save(legacyVal);
                            return new ConfigLoadResult<T>(ConfigRecoveryStatus.MigratedFromLegacy, legacyVal, _generation, "Migrated legacy JSON configuration to Envelope v2.");
                        }
                    }

                    // Path C: Primary missing or corrupted — recover ONLY from cryptographically verified .bak
                    if (File.Exists(BackupPath) && TryReadVerifiedEnvelope(BackupPath, out var bakEnv) && bakEnv is not null)
                    {
                        string bakContent = File.ReadAllText(BackupPath);
                        SnapshotIntegrityManager.WriteAllTextAtomic(ConfigPath, bakContent);
                        string hash = SnapshotIntegrityManager.ComputeFileSha256(ConfigPath);
                        SnapshotIntegrityManager.WriteAllTextAtomic(ChecksumPath, hash);
                        _generation = Math.Max(_generation, bakEnv.Generation);
                        return new ConfigLoadResult<T>(
                            ConfigRecoveryStatus.RecoveredFromBackup,
                            bakEnv.Payload,
                            bakEnv.Generation,
                            $"Recovered verified last-known-good backup (generation {bakEnv.Generation}).");
                    }

                    if (!File.Exists(ConfigPath))
                        return new ConfigLoadResult<T>(ConfigRecoveryStatus.NotFound, null, 0, "Configuration file does not exist.");

                    return new ConfigLoadResult<T>(
                        ConfigRecoveryStatus.FailedCorruptedNoValidBackup,
                        null,
                        0,
                        "Primary configuration is corrupted and no verified backup is available; original file preserved.");
                }
                catch (IOException ex)
                {
                    return new ConfigLoadResult<T>(ConfigRecoveryStatus.FailedIoOrLocked, null, 0, $"I/O or lock error: {ex.Message}");
                }
            }
        }

        public bool TryRollback()
        {
            lock (_sync)
            {
                if (!File.Exists(BackupPath)) return false;
                if (!TryReadVerifiedEnvelope(BackupPath, out var bakEnv) || bakEnv is null)
                    return false; // never restore an unverified/corrupted backup!

                string backupContent = File.ReadAllText(BackupPath);
                SnapshotIntegrityManager.WriteAllTextAtomic(ConfigPath, backupContent);
                string hash = SnapshotIntegrityManager.ComputeFileSha256(ConfigPath);
                SnapshotIntegrityManager.WriteAllTextAtomic(ChecksumPath, hash);
                _generation = Math.Max(_generation, bakEnv.Generation);
                return true;
            }
        }

        private bool TryReadVerifiedEnvelope(string path, out ConfigEnvelope? envelope)
        {
            envelope = null;
            try
            {
                string raw = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(raw);
                if (!doc.RootElement.TryGetProperty("envelopeVersion", out var verProp) &&
                    !doc.RootElement.TryGetProperty("EnvelopeVersion", out verProp))
                    return false;

                if (verProp.ValueKind != JsonValueKind.Number || verProp.GetInt32() != CurrentEnvelopeVersion)
                    return false;

                var parsed = JsonSerializer.Deserialize<ConfigEnvelope>(raw, JsonOpts);
                if (parsed is null || parsed.Payload is null || parsed.Generation < 1 || string.IsNullOrWhiteSpace(parsed.PayloadSha256))
                    return false;

                if (parsed.SchemaVersion != _expectedSchemaVersion)
                    return false;

                string recomputed = ComputeStringSha256(JsonSerializer.Serialize(parsed.Payload, CanonicalOpts));
                if (!string.Equals(recomputed, parsed.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                    return false;

                envelope = parsed;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static bool TryReadLegacyRaw(string path, out T? value)
        {
            value = null;
            try
            {
                string raw = File.ReadAllText(path);
                value = JsonSerializer.Deserialize<T>(raw, JsonOpts);
                return value is not null;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static string ComputeStringSha256(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
    }
}
