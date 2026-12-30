using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.EngineBuilds;

namespace LR.Core.Tests.Services;

public class AudioSfxTrimTests
{
    private static ModelPreset Preset(params (string Key, string Value)[] settings) => new()
    {
        Name = "MOSS-SoundEffect",
        ModelPath = @"C:\models\moss.gguf",
        EngineSettings = settings.ToDictionary(x => x.Key, x => x.Value),
    };

    private static ModelPreset EnabledPreset(params (string Key, string Value)[] settings) =>
        Preset(new[] { (AudioPresetSettings.SfxTrimLeadingSilence, "true") }.Concat(settings).ToArray());

    private static AudioSfxSettings Settings(
        double pad = 3, double min = 4, double max = 30, double defaultDuration = 10,
        double thresholdDb = -50, int preRollMs = 20, long defaultSeed = 0,
        int retryCount = 1, IReadOnlyList<long>? retrySeeds = null) =>
        new(pad, min, max, defaultDuration, thresholdDb, preRollMs, defaultSeed,
            retryCount, retrySeeds ?? new long[] { 42, 2 });

    private static byte[] Wav(int sampleRate, int channels, int frames, Action<int, short[]> writeFrame)
    {
        var data = new byte[frames * channels * 2];
        var samples = new short[channels];
        for (var f = 0; f < frames; f++)
        {
            Array.Clear(samples);
            writeFrame(f, samples);
            for (var c = 0; c < channels; c++)
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan((f * channels + c) * 2, 2), samples[c]);
        }
        return WavFromPcm(sampleRate, channels, data);
    }

    private static byte[] WavFromPcm(int sampleRate, int channels, byte[] data)
    {
        var wav = new byte[44 + data.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + data.Length);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), data.Length);
        Buffer.BlockCopy(data, 0, wav, 44, data.Length);
        return wav;
    }

    private static AudioSfxSettings ParseValid((string, string)? pad = null, (string, string)? threshold = null, (string, string)? min = null)
    {
        var list = new List<(string Key, string Value)> { (AudioPresetSettings.SfxTrimLeadingSilence, "true") };
        if (pad is { } p) list.Add(p);
        if (threshold is { } t) list.Add(t);
        if (min is { } m) list.Add(m);
        return AudioPresetSettings.SfxSettingsOf(Preset(list.ToArray()))!;
    }

    [Fact]
    public void SfxSettingsOf_DisabledOrAbsent_ReturnsNull()
    {
        Assert.Null(AudioPresetSettings.SfxSettingsOf(Preset()));
        Assert.Null(AudioPresetSettings.SfxSettingsOf(Preset((AudioPresetSettings.SfxTrimLeadingSilence, "false"))));
    }

    [Fact]
    public void SfxSettingsOf_UsesDefaults()
    {
        var s = ParseValid();
        Assert.Equal(3, s.WindowPadSec);
        Assert.Equal(4, s.MinWindowSec);
        Assert.Equal(30, s.MaxWindowSec);
        Assert.Equal(10, s.DefaultDurationSec);
        Assert.Equal(-50, s.OnsetThresholdDbfs);
        Assert.Equal(20, s.PreRollMs);
        Assert.Equal(0, s.DefaultSeed);
        Assert.Equal(1, s.SilenceRetryCount);
        Assert.Equal(new long[] { 42, 2 }, s.SilenceRetrySeeds);
    }

    [Fact]
    public void SfxSettingsOf_RejectsInvalidValues()
    {
        Assert.Throws<InvalidOperationException>(() =>
            AudioPresetSettings.SfxSettingsOf(Preset((AudioPresetSettings.SfxTrimLeadingSilence, "yes"))));
        Assert.Throws<InvalidOperationException>(() =>
            AudioPresetSettings.SfxSettingsOf(Preset(
                (AudioPresetSettings.SfxTrimLeadingSilence, "true"),
                (AudioPresetSettings.SfxOnsetThresholdDbfs, "3"))));
        Assert.Throws<InvalidOperationException>(() =>
            AudioPresetSettings.SfxSettingsOf(Preset(
                (AudioPresetSettings.SfxTrimLeadingSilence, "true"),
                (AudioPresetSettings.SfxMaxWindowSec, "1"),
                (AudioPresetSettings.SfxMinWindowSec, "4"))));
    }

    [Fact]
    public void SfxSettingsOf_ParsesOverrides()
    {
        var s = AudioPresetSettings.SfxSettingsOf(Preset(
            (AudioPresetSettings.SfxTrimLeadingSilence, "true"),
            (AudioPresetSettings.SfxWindowPadSec, "1.5"),
            (AudioPresetSettings.SfxMinWindowSec, "2"),
            (AudioPresetSettings.SfxMaxWindowSec, "12"),
            (AudioPresetSettings.SfxDefaultDurationSec, "0.5"),
            (AudioPresetSettings.SfxOnsetThresholdDbfs, "-40"),
            (AudioPresetSettings.SfxPreRollMs, "50"),
            (AudioPresetSettings.SfxDefaultSeed, "42"),
            (AudioPresetSettings.SfxSilenceRetryCount, "2"),
            (AudioPresetSettings.SfxSilenceRetrySeeds, "2, 42, 7")))!;
        Assert.Equal(1.5, s.WindowPadSec);
        Assert.Equal(2, s.MinWindowSec);
        Assert.Equal(12, s.MaxWindowSec);
        Assert.Equal(0.5, s.DefaultDurationSec);
        Assert.Equal(-40, s.OnsetThresholdDbfs);
        Assert.Equal(50, s.PreRollMs);
        Assert.Equal(42, s.DefaultSeed);
        Assert.Equal(2, s.SilenceRetryCount);
        Assert.Equal(new long[] { 2, 42, 7 }, s.SilenceRetrySeeds);
    }

    [Fact]
    public void SfxSettingsOf_RejectsInvalidSeeds()
    {
        Assert.Throws<InvalidOperationException>(() =>
            AudioPresetSettings.SfxSettingsOf(Preset(
                (AudioPresetSettings.SfxTrimLeadingSilence, "true"),
                (AudioPresetSettings.SfxDefaultSeed, "-1"))));
        Assert.Throws<InvalidOperationException>(() =>
            AudioPresetSettings.SfxSettingsOf(Preset(
                (AudioPresetSettings.SfxTrimLeadingSilence, "true"),
                (AudioPresetSettings.SfxSilenceRetrySeeds, "42,nope"))));
    }

    [Theory]
    [InlineData(0.5, 4.0)]
    [InlineData(2.0, 5.0)]
    [InlineData(10.0, 13.0)]
    [InlineData(28.0, 30.0)]
    [InlineData(30.0, 30.0)]
    public void ApplyWindow_PadsAndClampsRequestedDuration(double requested, double expectedWindow)
    {
        var settings = Settings();
        var request = new JsonObject
        {
            ["text"] = "quack",
            ["options"] = new JsonObject { ["duration_sec"] = requested },
        };

        var window = AudioSfxPostProcessor.ApplyWindow(request, settings);

        Assert.Equal(requested, window.RequestedSec);
        Assert.Equal(expectedWindow, window.WindowSec);
        Assert.Equal(expectedWindow, request["options"]!["duration_sec"]!.GetValue<double>());
        Assert.Equal(0, window.Seed);
        Assert.Equal(0, request["options"]!["seed"]!.GetValue<long>());
    }

    [Fact]
    public void ApplyWindow_SetsDefaultSeedAndPreservesExplicitSeed()
    {
        var settings = Settings(defaultSeed: 42);

        var omitted = new JsonObject { ["options"] = new JsonObject { ["duration_sec"] = 0.5 } };
        var a = AudioSfxPostProcessor.ApplyWindow(omitted, settings);
        Assert.Equal(42, a.Seed);
        Assert.Equal(42, omitted["options"]!["seed"]!.GetValue<long>());

        var explicitSeed = new JsonObject { ["options"] = new JsonObject { ["duration_sec"] = 0.5, ["seed"] = 7L } };
        var b = AudioSfxPostProcessor.ApplyWindow(explicitSeed, settings);
        Assert.Equal(7, b.Seed);
        Assert.Equal(7, explicitSeed["options"]!["seed"]!.GetValue<long>());

        Assert.Throws<InvalidOperationException>(() =>
            AudioSfxPostProcessor.ApplyWindow(
                new JsonObject { ["options"] = new JsonObject { ["seed"] = -1 } }, settings));
        Assert.Throws<InvalidOperationException>(() =>
            AudioSfxPostProcessor.ApplyWindow(
                new JsonObject { ["options"] = new JsonObject { ["seed"] = "abc" } }, settings));
    }

    [Fact]
    public void RetrySeedsFor_ExcludesPrimaryAndHonorsCount()
    {
        Assert.Equal(new long[] { 42 },
            AudioSfxPostProcessor.RetrySeedsFor(0, Settings(retryCount: 1)));
        Assert.Equal(new long[] { 2 },
            AudioSfxPostProcessor.RetrySeedsFor(42, Settings(retryCount: 1)));
        Assert.Equal(new long[] { 42, 2 },
            AudioSfxPostProcessor.RetrySeedsFor(7, Settings(retryCount: 3)));
        Assert.Empty(AudioSfxPostProcessor.RetrySeedsFor(0, Settings(retryCount: 0)));
    }

    [Fact]
    public void SetSeed_UpdatesRequestOptions()
    {
        var request = new JsonObject { ["options"] = new JsonObject { ["seed"] = 0 } };
        AudioSfxPostProcessor.SetSeed(request, 42);
        Assert.Equal(42, request["options"]!["seed"]!.GetValue<long>());
    }

    [Fact]
    public void ApplyWindow_UsesDefaultDurationAndStringValue()
    {
        var settings = Settings();
        var omitted = new JsonObject { ["text"] = "quack" };
        var a = AudioSfxPostProcessor.ApplyWindow(omitted, settings);
        Assert.Equal(10, a.RequestedSec);
        Assert.Equal(13, a.WindowSec);
        Assert.Equal(13, omitted["options"]!["duration_sec"]!.GetValue<double>());

        var asString = new JsonObject { ["options"] = new JsonObject { ["duration_sec"] = "0.5" } };
        var b = AudioSfxPostProcessor.ApplyWindow(asString, settings);
        Assert.Equal(0.5, b.RequestedSec);
        Assert.Equal(4, b.WindowSec);
    }

    [Fact]
    public void ApplyWindow_InvalidOptionsThrows()
    {
        Assert.Throws<InvalidOperationException>(() =>
            AudioSfxPostProcessor.ApplyWindow(new JsonObject { ["options"] = new JsonObject { ["duration_sec"] = "nope" } }, Settings()));
        Assert.Throws<InvalidOperationException>(() =>
            AudioSfxPostProcessor.ApplyWindow(new JsonObject { ["options"] = "bad" }, Settings()));
    }

    [Fact]
    public void TrimWav_TrimsLeadingSilenceWithPreRoll()
    {
        const int sr = 48000;
        var onsetFrame = sr * 2;
        var wav = Wav(sr, 1, sr * 5, (f, s) => s[0] = f >= onsetFrame ? (short)12000 : (short)0);
        var settings = Settings(preRollMs: 20);

        var result = AudioSfxPostProcessor.TrimWav(wav, 0.5, settings);

        Assert.Equal(AudioSfxTrimStatus.Trimmed, result.Status);
        Assert.NotNull(result.Bytes);
        Assert.NotNull(result.Info);
        Assert.Equal(onsetFrame * 1000.0 / sr, result.Info!.OnsetMs, 3);
        Assert.Equal(24000, result.Info.OutputFrames);
        Assert.Equal(48000, result.Info.SampleRate);
        Assert.Equal(12000, result.Info.Peak);
        Assert.Equal(44 + 24000 * 2, result.Bytes!.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(result.Bytes, 0, 4));
        Assert.Equal(44 + 24000 * 2 - 8, BinaryPrimitives.ReadInt32LittleEndian(result.Bytes.AsSpan(4, 4)));
        Assert.Equal(24000 * 2, BinaryPrimitives.ReadInt32LittleEndian(result.Bytes.AsSpan(40, 4)));
        // The first copied frame is pre-roll (silence), then the onset arrives 20 ms later.
        var preRollFrames = (int)Math.Round(0.020 * sr);
        var beforeOnset = BinaryPrimitives.ReadInt16LittleEndian(result.Bytes.AsSpan(44 + (preRollFrames - 1) * 2, 2));
        var atOnset = BinaryPrimitives.ReadInt16LittleEndian(result.Bytes.AsSpan(44 + preRollFrames * 2, 2));
        Assert.Equal(0, beforeOnset);
        Assert.Equal(12000, atOnset);
    }

    [Fact]
    public void TrimWav_PreservesStereoAndZeroPadsWhenNearEnd()
    {
        const int sr = 48000;
        // Left silent, right audible only in the final 0.1 s.
        var start = sr - 4800;
        var wav = Wav(sr, 2, sr, (f, s) =>
        {
            s[0] = 0;
            s[1] = f >= start ? (short)-15000 : (short)0;
        });

        var result = AudioSfxPostProcessor.TrimWav(wav, 0.5, Settings(preRollMs: 0));

        Assert.Equal(AudioSfxTrimStatus.Trimmed, result.Status);
        Assert.Equal(2, result.Info!.Channels);
        Assert.Equal(sr / 2, result.Info.OutputFrames);
        Assert.Equal(44 + sr / 2 * 4, result.Bytes!.Length);
        var secondFrameRight = BinaryPrimitives.ReadInt16LittleEndian(result.Bytes.AsSpan(44 + 2, 2));
        Assert.Equal(-15000, secondFrameRight);
        // Tail beyond original audio is zero-padded.
        var lastFrameLeft = BinaryPrimitives.ReadInt16LittleEndian(result.Bytes.AsSpan(44 + (sr / 2 - 1) * 4, 2));
        Assert.Equal(0, lastFrameLeft);
    }

    [Fact]
    public void TrimWav_SilentDcOffset_ReturnsSilent()
    {
        const int sr = 48000;
        var wav = Wav(sr, 1, sr, (_, s) => s[0] = 3);
        var result = AudioSfxPostProcessor.TrimWav(wav, 0.5, Settings());
        Assert.Equal(AudioSfxTrimStatus.Silent, result.Status);
        Assert.Null(result.Bytes);
        Assert.Equal(3, result.Info!.Peak);
    }

    [Fact]
    public void TrimWav_UnsupportedFormats_ReturnUnsupported()
    {
        Assert.Equal(AudioSfxTrimStatus.UnsupportedFormat,
            AudioSfxPostProcessor.TrimWav(Encoding.ASCII.GetBytes("not a wav"), 0.5, Settings()).Status);

        // 24-bit PCM header is valid RIFF but unsupported.
        var wav = Wav(48000, 1, 100, (_, s) => s[0] = 1000);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 24);
        Assert.Equal(AudioSfxTrimStatus.UnsupportedFormat,
            AudioSfxPostProcessor.TrimWav(wav, 0.5, Settings()).Status);
    }

    [Fact]
    public void TrimResult_RewritesAudioAndTiming()
    {
        const int sr = 48000;
        var onset = 48000;
        var wav = Wav(sr, 1, sr * 2, (f, s) => s[0] = f >= onset ? (short)9000 : (short)0);
        var result = new JsonObject
        {
            ["audio"] = Convert.ToBase64String(wav),
            ["sample_rate"] = sr,
            ["channels"] = 1,
            ["timing"] = new JsonObject { ["wall_ms"] = 40000.0, ["audio_duration_ms"] = 2000.0, ["rtf"] = 20.0 },
        };

        var trim = AudioSfxPostProcessor.TrimResult(result, Settings(), 0.5, 2.0);

        Assert.Equal(AudioSfxTrimStatus.Trimmed, trim.Status);
        var decoded = Convert.FromBase64String(result["audio"]!.GetValue<string>());
        Assert.Equal(44 + 24000 * 2, decoded.Length);
        Assert.Equal(500, result["timing"]!["audio_duration_ms"]!.GetValue<double>());
        Assert.Equal(80, result["timing"]!["rtf"]!.GetValue<double>());
    }

    [Fact]
    public void TrimResult_NoAudioOrSilentDoesNotMutate()
    {
        var noAudio = new JsonObject { ["text"] = "x" };
        Assert.Equal(AudioSfxTrimStatus.NoAudio,
            AudioSfxPostProcessor.TrimResult(noAudio, Settings(), 0.5, 4).Status);

        var silentWav = Wav(48000, 1, 4800, (_, s) => s[0] = 0);
        var silent = new JsonObject { ["audio"] = Convert.ToBase64String(silentWav) };
        var before = silent["audio"]!.GetValue<string>();
        Assert.Equal(AudioSfxTrimStatus.Silent,
            AudioSfxPostProcessor.TrimResult(silent, Settings(), 0.5, 0.1).Status);
        Assert.Equal(before, silent["audio"]!.GetValue<string>());
    }
}
