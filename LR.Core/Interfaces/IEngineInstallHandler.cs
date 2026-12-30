using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// Engine-specific knowledge the engine-build registry needs about an install on disk: how to tell
/// a usable install from a missing or half-set-up one, and what can be re-read from its files. One
/// per engine that has managed installs.
/// </summary>
public interface IEngineInstallHandler
{
    ServerEngine Engine { get; }

    /// <summary>True if <paramref name="installPath"/> still holds this engine's files.</summary>
    bool IsInstallPresent(string installPath);

    /// <summary>True if the install is complete enough for a server to run from it.</summary>
    bool IsReady(string installPath);

    /// <summary>
    /// Updates fields that can be read straight from the install's files (e.g. its version) —
    /// called during reconciliation. No-op for engines whose files don't record anything useful.
    /// </summary>
    void RefreshFromDisk(EngineBuild build);
}
