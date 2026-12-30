using System.Globalization;

using LR.Core.Models;

namespace LR.Core.Services.EngineBuilds;

/// <summary>
/// Router-side sound-effect post-processing settings for audio.cpp presets. They are opt-in:
/// when <see cref="AudioPresetSettings.SfxTrimLeadingSilence"/> is not <c>true</c> the preset keeps
/// the legacy pass-through behavior.
/// </summary>
public sealed record AudioSfxSettings(
    double WindowPadSec,
    double MinWindowSec,
    double MaxWindowSec,
    double DefaultDurationSec,
    double OnsetThresholdDbfs,
    int PreRollMs);

public static partial class AudioPresetSettings
{
    public const string SfxTrimLeadingSilence = "audio.sfxTrimLeadingSilence";
    public const string SfxWindowPadSec = "audio.sfxWindowPadSec";
    public const string SfxMinWindowSec = "audio.sfxMinWindowSec";
    public const string SfxMaxWindowSec = "audio.sfxMaxWindowSec";
    public const string SfxDefaultDurationSec = "audio.sfxDefaultDurationSec";
    public const string SfxOnsetThresholdDbfs = "audio.sfxOnsetThresholdDbfs";
    public const string SfxPreRollMs = "audio.sfxPreRollMs";

    /// <summary>
    /// Returns the opt-in SFX settings for <paramref name="preset"/>, or null when the preset has
    /// not enabled <see cref="SfxTrimLeadingSilence"/>.
    /// </summary>
    public static AudioSfxSettings? SfxSettingsOf(ModelPreset preset)
    {
        if (Text(preset.EngineSettings, SfxTrimLeadingSilence) is not { } raw) return null;
        if (!bool.TryParse(raw, out var enabled))
            throw new InvalidOperationException($"audio.cpp setting {SfxTrimLeadingSilence} must be true or false, not '{raw}'.");
        if (!enabled) return null;

        var pad = Decimal(preset.EngineSettings, SfxWindowPadSec, min: 0) ?? 3;
        var minWindow = Decimal(preset.EngineSettings, SfxMinWindowSec, min: 0.1) ?? 4;
        var maxWindow = Decimal(preset.EngineSettings, SfxMaxWindowSec, min: 0.1) ?? 30;
        if (maxWindow < minWindow)
            throw new InvalidOperationException(
                $"audio.cpp setting {SfxMaxWindowSec} must be at least {SfxMinWindowSec}.");
        var defaultDuration = Decimal(preset.EngineSettings, SfxDefaultDurationSec, min: 0.1) ?? 10;
        var threshold = Decimal(preset.EngineSettings, SfxOnsetThresholdDbfs, min: -120) ?? -50;
        if (threshold > 0)
            throw new InvalidOperationException(
                $"audio.cpp setting {SfxOnsetThresholdDbfs} must be between -120 and 0, not '{threshold.ToString(CultureInfo.InvariantCulture)}'.");
        var preRoll = Int(preset.EngineSettings, SfxPreRollMs, min: 0, max: 1000) ?? 20;

        return new AudioSfxSettings(pad, minWindow, maxWindow, defaultDuration, threshold, preRoll);
    }
}
