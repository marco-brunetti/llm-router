using System.Text.Json;

using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.EngineBuilds;
using LR.Providers.AudioCpp;

namespace LR.Core.Tests.Services;

public class AudioCppTests
{
    private static ModelPreset AcePreset(params (string Key, string Value)[] settings) => new()
    {
        Name = "ACE-Music",
        ModelPath = @"C:\models\ace-music-v1-flash-q4_0.gguf",
        Threads = 8,
        EngineSettings = new[] {
                (Key: AudioPresetSettings.Family, Value: "ace_music"),
                (Key: AudioPresetSettings.Task, Value: "gen"),
                (Key: AudioPresetSettings.Mode, Value: "offline"),
            }.Concat(settings).ToDictionary(x => x.Key, x => x.Value),
    };

    [Fact]
    public void ServeArgs_UsesOneModelAliasAndCommonSettings()
    {
        var args = AudioPresetSettings.ServeArgs(AcePreset(
            (AudioPresetSettings.Backend, "cuda"),
            (AudioPresetSettings.BusyTimeoutMs, "900000"),
            (AudioPresetSettings.SessionOptions, "mem_saver=true"),
            (AudioPresetSettings.RequestOptions, "duration_sec=30")), "127.0.0.1", 8123);

        Assert.Contains("--no-ui", args);
        Assert.Equal("127.0.0.1", args[args.IndexOf("--host") + 1]);
        Assert.Equal("8123", args[args.IndexOf("--port") + 1]);
        Assert.Equal("cuda", args[args.IndexOf("--backend") + 1]);
        Assert.Equal("ace_music", args[args.IndexOf("--family") + 1]);
        Assert.Equal("gen", args[args.IndexOf("--task") + 1]);
        Assert.Equal("offline", args[args.IndexOf("--mode") + 1]);
        Assert.Equal(@"C:\models\ace-music-v1-flash-q4_0.gguf", args[args.IndexOf("--model") + 1]);
        Assert.Equal(AudioPresetSettings.ServedModelName, args[args.IndexOf("--model-id") + 1]);
        Assert.Contains("900000", args);
        Assert.Contains("mem_saver=true", args);
        Assert.Contains("duration_sec=30", args);
    }

    [Fact]
    public void ServeArgs_MapsAceMusicConvenienceSettings()
    {
        var args = AudioPresetSettings.ServeArgs(AcePreset(
            (AudioPresetSettings.Lora, "my-lora.safetensors"),
            (AudioPresetSettings.LoraScale, "1"),
            (AudioPresetSettings.MemSaverLevel, "2"),
            (AudioPresetSettings.PerfMode, "cuda_perf")), "127.0.0.1", 8080);

        Assert.Contains("ace_music.lora=my-lora.safetensors", args);
        Assert.Contains("ace_music.lora_scale=1", args);
        Assert.Contains("ace_music.mem_saver_level=2", args);
        Assert.Contains("ace_music.perf_mode=cuda_perf", args);
    }

    [Fact]
    public void ServeArgs_ExplicitAceMusicSessionOptionsWinOverConvenienceSettings()
    {
        var args = AudioPresetSettings.ServeArgs(AcePreset(
            (AudioPresetSettings.SessionOptions, "ace_music.lora=explicit-lora\nlora_scale=0.5\nace_music.mem_saver_level=0\nperf_mode=off"),
            (AudioPresetSettings.Lora, "convenience-lora"),
            (AudioPresetSettings.LoraScale, "1"),
            (AudioPresetSettings.MemSaverLevel, "2"),
            (AudioPresetSettings.PerfMode, "cuda_perf")), "127.0.0.1", 8080);

        Assert.Contains("ace_music.lora=explicit-lora", args);
        Assert.Contains("lora_scale=0.5", args);
        Assert.Contains("ace_music.mem_saver_level=0", args);
        Assert.Contains("perf_mode=off", args);
        Assert.DoesNotContain("ace_music.lora=convenience-lora", args);
        Assert.DoesNotContain("ace_music.lora_scale=1", args);
        Assert.DoesNotContain("ace_music.mem_saver_level=2", args);
        Assert.DoesNotContain("ace_music.perf_mode=cuda_perf", args);
    }

    [Fact]
    public void ServeArgs_ExplicitDeprecatedMemSaverSuppressesMemSaverLevel()
    {
        var args = AudioPresetSettings.ServeArgs(AcePreset(
            (AudioPresetSettings.SessionOptions, "mem_saver=true"),
            (AudioPresetSettings.MemSaverLevel, "2")), "127.0.0.1", 8080);

        Assert.Contains("mem_saver=true", args);
        Assert.DoesNotContain("ace_music.mem_saver_level=2", args);
    }

    [Fact]
    public void ServeArgs_RejectsAceMusicConvenienceSettingsForOtherFamilies()
    {
        ModelPreset SpeechPreset(string key, string value) => new()
        {
            Name = "Speech",
            ModelPath = @"C:\models\tts.gguf",
            EngineSettings = new()
            {
                [AudioPresetSettings.Family] = "kokoro",
                [AudioPresetSettings.Task] = "tts",
                [key] = value,
            },
        };

        Assert.Throws<InvalidOperationException>(() =>
            AudioPresetSettings.ServeArgs(SpeechPreset(AudioPresetSettings.Lora, "voice"), "127.0.0.1", 8080));
        Assert.Throws<InvalidOperationException>(() =>
            AudioPresetSettings.ServeArgs(SpeechPreset(AudioPresetSettings.LoraScale, "0.5"), "127.0.0.1", 8080));
        Assert.Throws<InvalidOperationException>(() =>
            AudioPresetSettings.ServeArgs(SpeechPreset(AudioPresetSettings.MemSaverLevel, "1"), "127.0.0.1", 8080));
        Assert.Throws<InvalidOperationException>(() =>
            AudioPresetSettings.ServeArgs(SpeechPreset(AudioPresetSettings.PerfMode, "off"), "127.0.0.1", 8080));
    }

    [Fact]
    public void ServeArgs_RequiresFamilyAndTask()
    {
        var missingFamily = new ModelPreset { Name = "x", ModelPath = "a.gguf", EngineSettings = new() { [AudioPresetSettings.Task] = "gen" } };
        Assert.Throws<InvalidOperationException>(() => AudioPresetSettings.ServeArgs(missingFamily, "127.0.0.1", 8080));

        var badTask = new ModelPreset
        {
            Name = "x", ModelPath = "a.gguf",
            EngineSettings = new() { [AudioPresetSettings.Family] = "ace_music", [AudioPresetSettings.Task] = "bogus" },
        };
        Assert.Throws<InvalidOperationException>(() => AudioPresetSettings.ServeArgs(badTask, "127.0.0.1", 8080));
    }

    [Fact]
    public void ServeArgs_RejectsRouterOwnedExtraArguments()
    {
        var preset = AcePreset((AudioPresetSettings.ExtraArgs, "--host 0.0.0.0"));
        var ex = Assert.Throws<InvalidOperationException>(() => AudioPresetSettings.ServeArgs(preset, "127.0.0.1", 8080));
        Assert.Contains("--host", ex.Message);
    }

    [Fact]
    public void EnvironmentOf_RejectsProtectedVariables()
    {
        var preset = AcePreset((AudioPresetSettings.Environment, "PATH=/evil"));
        Assert.Throws<InvalidOperationException>(() => AudioPresetSettings.EnvironmentOf(preset));
    }

    [Fact]
    public void TaskKinds_MapToPlaygroundModes()
    {
        Assert.Equal(AudioTaskKind.Music, AudioPresetSettings.KindOfTask("gen"));
        Assert.Equal(AudioTaskKind.Speech, AudioPresetSettings.KindOfTask("tts"));
        Assert.Equal(AudioTaskKind.Speech, AudioPresetSettings.KindOfTask("clon"));
        Assert.Equal(AudioTaskKind.Speech, AudioPresetSettings.KindOfTask("vdes"));
        Assert.Equal(AudioTaskKind.Transcription, AudioPresetSettings.KindOfTask("asr"));
        Assert.Equal(AudioTaskKind.Transcription, AudioPresetSettings.KindOfTask("wake"));
        Assert.Equal(AudioTaskKind.AudioTransform, AudioPresetSettings.KindOfTask("spk"));
        Assert.Equal(AudioTaskKind.AudioTransform, AudioPresetSettings.KindOfTask("turn"));
        foreach (var task in new[] { "vdes", "wake", "spk", "turn" })
            Assert.Contains(task, AudioPresetSettings.TaskValues);
        Assert.Equal(AudioTaskKind.AudioTransform, AudioPresetSettings.KindOfTask("vc"));
    }

    [Fact]
    public void ServeArgs_IgnoresRouterSfxSettings()
    {
        var baseline = AudioPresetSettings.ServeArgs(AcePreset(), "127.0.0.1", 8080);
        var withSfx = AudioPresetSettings.ServeArgs(AcePreset(
            (AudioPresetSettings.SfxTrimLeadingSilence, "true"),
            (AudioPresetSettings.SfxWindowPadSec, "3"),
            (AudioPresetSettings.SfxMinWindowSec, "4"),
            (AudioPresetSettings.SfxMaxWindowSec, "30"),
            (AudioPresetSettings.SfxDefaultDurationSec, "10"),
            (AudioPresetSettings.SfxOnsetThresholdDbfs, "-50"),
            (AudioPresetSettings.SfxPreRollMs, "20")), "127.0.0.1", 8080);
        Assert.Equal(baseline, withSfx);
    }

    [Fact]
    public void RewriteJsonModel_ReplacesClientModelWithAlias()
    {
        var rewritten = AudioCppProvider.RewriteJsonModel("{\"model\":\"ACE-Music\",\"input\":\"hello\"}");
        using var doc = JsonDocument.Parse(rewritten);
        Assert.Equal(AudioPresetSettings.ServedModelName, doc.RootElement.GetProperty("model").GetString());
        Assert.Equal("hello", doc.RootElement.GetProperty("input").GetString());
    }

    [Fact]
    public void AudioError_ExtractsMessage()
    {
        Assert.Equal("bad option", AudioCppProvider.AudioError("{\"error\":{\"message\":\"bad option\"}}"));
        Assert.Equal("invalid_request_error", AudioCppProvider.AudioError("{\"error\":{\"type\":\"invalid_request_error\"}}"));
        Assert.Equal("not json", AudioCppProvider.AudioError("not json"));
    }

    [Fact]
    public void AudioCppPackageIsClassifiedAsAudio()
    {
        var model = new LocalModel
        {
            Name = "ACE Music",
            FilePath = @"C:\models\ace-music-v1-flash-q4_0.gguf",
            Architecture = "audiocpp",
        };
        Assert.Equal(ModelType.Audio, ModelKindClassifier.Classify(model));
        Assert.Equal(ModelTypeCategory.Audio, ModelKindClassifier.CategoryOf(ModelType.Audio));
        Assert.Contains(ServerEngine.AudioCpp, ModelEngineSupport.For(model));
    }
}
