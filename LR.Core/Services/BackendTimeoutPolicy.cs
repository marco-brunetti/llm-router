using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Resolves the backend-call timeout for a gateway request. A preset may override the
/// gateway-wide default, and a model name can map to several replicas; the largest configured
/// override wins so a slower replica is never cut off by a faster replica's setting.
/// </summary>
public static class BackendTimeoutPolicy
{
    /// <summary>
    /// Returns the timeout in seconds. 0 means no backend timeout. A positive preset override
    /// wins over the global setting; otherwise the global setting is used (clamped to >= 0).
    /// </summary>
    public static int Resolve(int globalSeconds, IEnumerable<ModelPreset>? presets)
    {
        var overrideSeconds = 0;
        if (presets is not null)
        {
            foreach (var preset in presets)
            {
                if (preset.BackendTimeoutSeconds is > 0)
                    overrideSeconds = Math.Max(overrideSeconds, preset.BackendTimeoutSeconds.Value);
            }
        }

        return overrideSeconds > 0 ? overrideSeconds : Math.Max(globalSeconds, 0);
    }
}
