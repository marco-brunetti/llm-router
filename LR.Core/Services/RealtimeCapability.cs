using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Which presets may serve <c>/v1/realtime</c>: llama.cpp presets whose audio model supports
/// llama.cpp's native realtime WebSocket endpoint (LFM3-Omni and similar).
///
/// A running llama.cpp server reports <c>modalities.audio</c> in <c>/props</c>; that is the
/// automatic signal. A preset can also opt in (or out) explicitly through
/// <see cref="PresetSetting"/> in <see cref="ModelPreset.EngineSettings"/> — needed to cold-start a
/// stopped audio model, or for a build that doesn't report the modality. No schema change: the
/// engine settings dictionary already carries per-engine keys.
/// </summary>
public static class RealtimeCapability
{
    /// <summary>Preset <c>EngineSettings</c> key: <c>true</c> enables, <c>false</c> disables, unset is automatic.</summary>
    public const string PresetSetting = "llamacpp.realtime";

    /// <summary>The explicit opt-in/out value, or null when unset (automatic).</summary>
    public static bool? ExplicitSetting(ModelPreset preset)
    {
        if (!preset.EngineSettings.TryGetValue(PresetSetting, out var raw) || string.IsNullOrWhiteSpace(raw))
            return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" or "on" => true,
            "false" or "0" or "no" or "off" => false,
            _ => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="preset"/> on <paramref name="owner"/> can serve a realtime voice
    /// session. Only llama.cpp has the native <c>/v1/realtime</c> endpoint today. An explicit
    /// setting wins; otherwise the backend's live <c>/props</c> must report audio input.
    /// </summary>
    public static bool CanServe(ModelPreset preset, ServerInstance? owner, LlamaServerProps? props)
    {
        if (owner is null || owner.Engine != ServerEngine.LlamaCpp)
            return false;

        if (ExplicitSetting(preset) is bool explicitValue)
            return explicitValue;

        return props?.Audio == true;
    }

    /// <summary>Whether a preset on <paramref name="engine"/> is the right kind of engine for /v1/realtime.</summary>
    public static bool IsSupportedEngine(ServerEngine engine) => engine == ServerEngine.LlamaCpp;
}
