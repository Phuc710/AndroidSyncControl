using System;
using System.Collections.Generic;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Diagnostics
{
    public enum DevelopmentToolAvailability
    {
        NotInstalled = 0,
        Available = 1,
        DegradedMissingDependency = 2,
        InvalidExecutable = 3,
        Unknown = 4,
    }

    public enum DevelopmentToolScopePolicy
    {
        AuthorizedQaAndDevOnly = 0,
    }

    public sealed record DevelopmentToolDescriptor(
        string ToolId,
        string DisplayName,
        string License,
        string? Version,
        string? ToolRootPath,
        string? ExecutablePath,
        long? ExecutableSizeBytes,
        string? ExecutableSha256,
        bool PeHeaderValid,
        DevelopmentToolAvailability Availability,
        IReadOnlyList<string> RequiredDependenciesPresent,
        IReadOnlyList<string> MissingDependencies,
        DevelopmentToolScopePolicy ScopePolicy,
        bool AutoLaunchPermitted,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset VerifiedAtUtc);

    public sealed record ManualToolLaunchResult(
        bool Launched,
        int? ProcessId,
        string Message,
        DevelopmentToolDescriptor Tool);
}

