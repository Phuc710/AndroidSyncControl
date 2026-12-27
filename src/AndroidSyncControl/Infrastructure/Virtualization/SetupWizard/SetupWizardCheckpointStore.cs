using System;
using System.Collections.Generic;
using System.IO;
using AndroidSyncControl.Infrastructure.Host.Configuration;

namespace AndroidSyncControl.Infrastructure.Virtualization.SetupWizard
{
    /// <summary>
    /// Atomic, idempotent checkpoint &amp; incremental cache store for TASK-EMU-003 Setup Wizard.
    /// Only verified steps are persisted; failed or cancelled runs roll back cleanly.
    /// </summary>
    public sealed class SetupWizardCheckpointStore
    {
        private readonly object _lock = new();
        private readonly AtomicConfigStore<SetupCheckpointState> _store;
        private SetupCheckpointState _state;

        public string StorePath => _store.ConfigPath;

        public SetupWizardCheckpointStore(string? checkpointFilePath = null)
        {
            string path = string.IsNullOrWhiteSpace(checkpointFilePath)
                ? Path.Combine(AppPaths.ConfigDir, "setup-wizard-checkpoint.json")
                : Path.GetFullPath(checkpointFilePath);

            _store = new AtomicConfigStore<SetupCheckpointState>(path, currentSchemaVersion: 1);
            var loaded = _store.LoadOrCreateDefault(() => new SetupCheckpointState());
            _state = loaded.Config ?? new SetupCheckpointState();
        }

        public SetupCheckpointState GetSnapshot()
        {
            lock (_lock)
            {
                return CloneState(_state);
            }
        }

        public bool TryGetValidCachedStep(SetupStepId step, string inputSignature, out SetupCheckpointRecord? record)
        {
            lock (_lock)
            {
                if (_state.VerifiedSteps.TryGetValue(step, out var existing) &&
                    existing.Verified &&
                    string.Equals(existing.InputSignature, inputSignature, StringComparison.Ordinal))
                {
                    record = existing;
                    return true;
                }

                record = null;
                return false;
            }
        }

        public void RecordVerifiedStep(
            SetupStepId step,
            string inputSignature,
            string summary,
            string? sdkPath = null,
            string? avdIniPath = null)
        {
            lock (_lock)
            {
                var nextSteps = new Dictionary<SetupStepId, SetupCheckpointRecord>(_state.VerifiedSteps)
                {
                    [step] = new SetupCheckpointRecord(
                        step,
                        Verified: true,
                        InputSignature: inputSignature ?? string.Empty,
                        Summary: summary ?? string.Empty,
                        VerifiedAtUtc: DateTimeOffset.UtcNow)
                };

                var nextState = _state with
                {
                    LastSdkPath = sdkPath ?? _state.LastSdkPath,
                    LastAvdIniPath = avdIniPath ?? _state.LastAvdIniPath,
                    VerifiedSteps = nextSteps,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };

                nextState.Validate();
                _store.Save(nextState);
                _state = nextState;
            }
        }

        public SetupCheckpointState CreateRollbackSnapshot()
        {
            lock (_lock)
            {
                return CloneState(_state);
            }
        }

        public void RestoreRollbackSnapshot(SetupCheckpointState snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            lock (_lock)
            {
                var restored = CloneState(snapshot);
                restored.Validate();
                _store.Save(restored);
                _state = restored;
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                var fresh = new SetupCheckpointState
                {
                    SchemaVersion = 1,
                    VerifiedSteps = new Dictionary<SetupStepId, SetupCheckpointRecord>(),
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };
                _store.Save(fresh);
                _state = fresh;
            }
        }

        private static SetupCheckpointState CloneState(SetupCheckpointState src) => new()
        {
            SchemaVersion = src.SchemaVersion,
            LastSdkPath = src.LastSdkPath,
            LastAvdIniPath = src.LastAvdIniPath,
            VerifiedSteps = new Dictionary<SetupStepId, SetupCheckpointRecord>(src.VerifiedSteps),
            UpdatedAtUtc = src.UpdatedAtUtc,
        };
    }
}

