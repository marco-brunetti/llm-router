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
    int PreRollMs,
    long DefaultSeed,
    int SilenceRetryCount,
    IReadOnlyList<long> SilenceRetrySeeds);

public static partial class AudioPresetSettings
{
    public const string SfxTrimLeadingSilence = "audio.sfxTrimLeadingSilence";
    public const string SfxWindowPadSec = "audio.sfxWindowPadSec";
    public const string SfxMinWindowSec = "audio.sfxMinWindowSec";
    public const string SfxMaxWindowSec = "audio.sfxMaxWindowSec";
    public const string SfxDefaultDurationSec = "audio.sfxDefaultDurationSec";
    public const string SfxOnsetThresholdDbfs = "audio.sfxOnsetThresholdDbfs";
    public const string SfxPreRollMs = "audio.sfxPreRollMs";
    public const string SfxDefaultSeed = "audio.sfxDefaultSeed";
    public const string SfxSilenceRetryCount = "audio.sfxSilenceRetryCount";
    public const string SfxSilenceRetrySeeds = "audio.sfxSilenceRetrySeeds";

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
        var defaultSeed = SeedValue(SfxDefaultSeed, Text(preset.EngineSettings, SfxDefaultSeed)) ?? 0;
        var retryCount = Int(preset.EngineSettings, SfxSilenceRetryCount, min: 0, max: 5) ?? 1;
        var retrySeeds = Text(preset.EngineSettings, SfxSilenceRetrySeeds) is { } retryRaw
            ? ParseSeeds(retryRaw)
            : new List<long> { 42, 2 };

        return new AudioSfxSettings(
            pad, minWindow, maxWindow, defaultDuration, threshold, preRoll,
            defaultSeed, retryCount, retrySeeds);
    }

    private static List<long> ParseSeeds(string raw)
    {
        var result = new List<long>();
        foreach (var part in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var seed = SeedValue(SfxSilenceRetrySeeds, part)
                ?? throw new InvalidOperationException($"audio.cpp setting {SfxSilenceRetrySeeds} has an empty seed entry.");
            if (!result.Contains(seed)) result.Add(seed);
        }
        return result;
    }

    private static long? SeedValue(string key, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
            value < 0 || value > uint.MaxValue)
            throw new InvalidOperationException(
                $"audio.cpp setting {key} must be a whole number between 0 and {uint.MaxValue}, not '{raw}'.");
        return value;
    }
}
