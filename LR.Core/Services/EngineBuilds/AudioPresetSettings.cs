using System.Globalization;
using System.Text.RegularExpressions;

using LR.Core.Models;

namespace LR.Core.Services.EngineBuilds;

/// <summary>
/// The audio.cpp settings a preset carries (in <see cref="ModelPreset.EngineSettings"/>) and how
/// they become arguments of <c>audiocpp_server</c>. <see cref="ModelPreset.ModelPath"/> is the
/// audio.cpp GGUF package (or package directory) on the machine that runs the server.
/// </summary>
public static partial class AudioPresetSettings
{
    public const string Family = "audio.family";
    public const string Task = "audio.task";
    public const string Mode = "audio.mode";
    public const string Backend = "audio.backend";
    public const string Device = "audio.device";
    public const string Threads = "audio.threads";
    public const string LoadOptions = "audio.loadOptions";
    public const string SessionOptions = "audio.sessionOptions";
    public const string RequestOptions = "audio.requestOptions";
    public const string BusyTimeoutMs = "audio.busyTimeoutMs";
    public const string MaxLoadedModels = "audio.maxLoadedModels";
    public const string Lora = "audio.lora";
    public const string LoraScale = "audio.loraScale";
    public const string MemSaverLevel = "audio.memSaverLevel";
    public const string PerfMode = "audio.perfMode";
    public const string ExtraArgs = "audio.extraArgs";
    public const string Environment = "audio.environment";

    /// <summary>The single model name each audio.cpp server is started (and called) under.</summary>
    public const string ServedModelName = "router-model";

    public static readonly IReadOnlyList<string> TaskValues =
    [
        "gen", "tts", "clon", "vc", "svc", "s2s", "asr", "align", "diar", "sep", "cls", "vad", "midi", "svs",
    ];

    public static readonly IReadOnlyList<string> ModeValues = ["offline", "streaming"];

    public static readonly IReadOnlyList<string> BackendValues =
    [
        "cuda", "cpu", "vulkan", "hip", "rocm", "metal", "sycl", "webgpu",
    ];

    public static readonly IReadOnlyList<string> PerfModeValues = ["off", "cuda_perf"];

    /// <summary>Flags the router owns; putting one in extra arguments is rejected.</summary>
    private static readonly HashSet<string> RouterOwnedFlags = new(StringComparer.Ordinal)
    {
        "--config", "--host", "--port", "--ui", "--no-ui", "--ui-management", "--models-root",
        "--backend", "--device", "--device-name", "--threads", "--family", "--task", "--mode",
        "--model", "--model-id", "--voice-ref", "--voice-id", "--reference-text",
        "--load-option", "--session-option", "--request-option", "--busy-timeout-ms",
        "--max-loaded-models", "--version", "--help", "-h",
    };

    private static readonly HashSet<string> ProtectedEnvironment = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "LD_PRELOAD", "LD_LIBRARY_PATH", "LD_AUDIT", "DYLD_INSERT_LIBRARIES",
        "DYLD_LIBRARY_PATH", "PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP", "VIRTUAL_ENV",
    };

    /// <summary>
    /// The arguments after the executable for <paramref name="preset"/> — one-model CLI startup,
    /// a loopback/LAN listen address, the served alias and the preset's audio.cpp settings.
    /// Throws <see cref="InvalidOperationException"/> for a setting audio.cpp would reject.
    /// </summary>
    public static List<string> ServeArgs(ModelPreset preset, string host, int port)
    {
        if (string.IsNullOrWhiteSpace(preset.ModelPath))
            throw new InvalidOperationException("The preset has no model — set the path to an audio.cpp GGUF package.");
        if (string.IsNullOrWhiteSpace(preset.Name))
            throw new InvalidOperationException("The preset needs a name.");

        var s = preset.EngineSettings;
        var family = RequiredText(s, Family, "The preset has no audio.cpp family (audio.family).");
        var task = RequiredOneOf(s, Task, TaskValues, "audio.task");
        var mode = OneOf(s, Mode, ModeValues) ?? "offline";
        var backend = OneOf(s, Backend, BackendValues) ?? "cuda";

        var args = new List<string>
        {
            "--no-ui",
            "--host", host,
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--backend", backend,
            "--family", family,
            "--task", task,
            "--mode", mode,
            "--model", preset.ModelPath.Trim(),
            "--model-id", ServedModelName,
            "--log",
        };

        if (Text(s, Device) is { } device)
            args.AddRange(["--device", device]);

        var threads = Int(s, Threads, min: 1) ?? (preset.Threads is > 0 ? preset.Threads.Value : null);
        if (threads is { } threadCount)
            args.AddRange(["--threads", Str(threadCount)]);

        var busy = Int(s, BusyTimeoutMs, min: 0);
        if (busy is { } busyMs)
            args.AddRange(["--busy-timeout-ms", Str(busyMs)]);

        var maxLoaded = Int(s, MaxLoadedModels, min: 0) ?? 1;
        args.AddRange(["--max-loaded-models", Str(maxLoaded)]);

        foreach (var option in OptionLines(s, LoadOptions))
            args.AddRange(["--load-option", option]);
        foreach (var option in OptionLines(s, SessionOptions))
            args.AddRange(["--session-option", option]);
        foreach (var option in OptionLines(s, RequestOptions))
            args.AddRange(["--request-option", option]);

        // Convenience fields map onto ACE Music's prefixed session options. Explicit
        // --session-option lines win when both set the same key.
        var aceFamily = string.Equals(family, "ace_music", StringComparison.OrdinalIgnoreCase);
        if (Text(s, Lora) is { } lora)
        {
            if (!aceFamily)
                throw new InvalidOperationException("audio.lora is an ACE Music convenience setting; add the family's own session option instead.");
            if (!HasOptionKey(s, SessionOptions, "ace_music.lora", "lora"))
                args.AddRange(["--session-option", $"ace_music.lora={lora}"]);
        }
        if (Decimal(s, LoraScale, min: 0) is { } loraScale)
        {
            if (!aceFamily)
                throw new InvalidOperationException("audio.loraScale is an ACE Music convenience setting; add the family's own session option instead.");
            if (!HasOptionKey(s, SessionOptions, "ace_music.lora_scale", "lora_scale"))
                args.AddRange(["--session-option", $"ace_music.lora_scale={loraScale.ToString("0.######", CultureInfo.InvariantCulture)}"]);
        }
        if (Int(s, MemSaverLevel, min: 0, max: 2) is { } level)
        {
            if (!aceFamily)
                throw new InvalidOperationException("audio.memSaverLevel is an ACE Music convenience setting; add the family's own session option instead.");
            if (!HasOptionKey(s, SessionOptions, "ace_music.mem_saver_level", "mem_saver_level", "ace_music.mem_saver", "mem_saver"))
                args.AddRange(["--session-option", $"ace_music.mem_saver_level={Str(level)}"]);
        }
        if (OneOf(s, PerfMode, PerfModeValues) is { } perf)
        {
            if (!aceFamily)
                throw new InvalidOperationException("audio.perfMode is an ACE Music convenience setting; add the family's own session option instead.");
            if (!HasOptionKey(s, SessionOptions, "ace_music.perf_mode", "perf_mode"))
                args.AddRange(["--session-option", $"ace_music.perf_mode={perf}"]);
        }

        foreach (var arg in Lines(s, ExtraArgs))
        {
            var flag = FlagName(arg);
            if (RouterOwnedFlags.Contains(flag))
                throw new InvalidOperationException($"{flag} is set by the router; remove it from the extra arguments.");
            args.Add(arg);
        }

        return args;
    }

    /// <summary>The preset's environment variables. Throws for a malformed or protected one.</summary>
    public static Dictionary<string, string> EnvironmentOf(ModelPreset preset)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Lines(preset.EngineSettings, Environment))
        {
            var separator = line.IndexOf('=');
            var name = separator > 0 ? line[..separator].Trim() : "";
            if (!EnvironmentNameRegex().IsMatch(name))
                throw new InvalidOperationException($"audio.cpp environment line '{line}' must look like NAME=value.");
            if (ProtectedEnvironment.Contains(name))
                throw new InvalidOperationException($"{name} can't be set for an audio.cpp server.");
            result[name] = line[(separator + 1)..];
        }
        return result;
    }

    /// <summary>Parsed audio family/task/mode/backend identifiers for the preset (blank-safe).</summary>
    public static string? FamilyOf(ModelPreset preset) => Text(preset.EngineSettings, Family);
    public static string? TaskOf(ModelPreset preset) => Text(preset.EngineSettings, Task)?.ToLowerInvariant();
    public static string? ModeOf(ModelPreset preset) => Text(preset.EngineSettings, Mode)?.ToLowerInvariant() ?? "offline";
    public static string? BackendOf(ModelPreset preset) => Text(preset.EngineSettings, Backend)?.ToLowerInvariant() ?? "cuda";
    public static int BusyTimeoutOf(ModelPreset preset) => Int(preset.EngineSettings, BusyTimeoutMs, min: 0) ?? 300000;

    /// <summary>Session option key=value pairs declared on the preset (for display/inspection).</summary>
    public static IReadOnlyDictionary<string, string> SessionOptionsOf(ModelPreset preset) => OptionMapOf(preset, SessionOptions);

    /// <summary>Default request option key=value pairs declared on the preset (for display/inspection).</summary>
    public static IReadOnlyDictionary<string, string> RequestOptionsOf(ModelPreset preset) => OptionMapOf(preset, RequestOptions);

    private static IReadOnlyDictionary<string, string> OptionMapOf(ModelPreset preset, string key)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Lines(preset.EngineSettings, key))
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            result[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return result;
    }

    /// <summary>The task's normalized playback/view kind used by the Playground.</summary>
    public static AudioTaskKind KindOfTask(string? task) => task?.ToLowerInvariant() switch
    {
        "tts" or "clon" => AudioTaskKind.Speech,
        "gen" => AudioTaskKind.Music,
        "asr" or "align" or "diar" => AudioTaskKind.Transcription,
        null or "" => AudioTaskKind.Task,
        _ => AudioTaskKind.AudioTransform,
    };

    private static string RequiredText(IReadOnlyDictionary<string, string> s, string key, string error) =>
        Text(s, key) ?? throw new InvalidOperationException(error);

    private static string RequiredOneOf(IReadOnlyDictionary<string, string> s, string key, IReadOnlyList<string> allowed, string label) =>
        OneOf(s, key, allowed) ?? throw new InvalidOperationException($"The preset has no {label}; pick one of {string.Join(", ", allowed)}.");

    private static IEnumerable<string> OptionLines(IReadOnlyDictionary<string, string> s, string key)
    {
        foreach (var line in Lines(s, key))
        {
            if (line.IndexOf('=') <= 0)
                throw new InvalidOperationException($"audio.cpp {key} line '{line}' must look like key=value.");
            yield return line;
        }
    }

    private static bool HasOptionKey(IReadOnlyDictionary<string, string> s, string key, params string[] aliases)
    {
        foreach (var option in OptionLines(s, key))
        {
            var eq = option.IndexOf('=');
            if (eq <= 0) continue;
            var name = option[..eq].Trim();
            if (aliases.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static string Str(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string? Text(IReadOnlyDictionary<string, string> s, string key) =>
        s.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw) ? raw.Trim() : null;

    private static string? OneOf(IReadOnlyDictionary<string, string> s, string key, IReadOnlyList<string> allowed)
    {
        if (Text(s, key) is not { } raw) return null;
        return allowed.FirstOrDefault(a => string.Equals(a, raw, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"audio.cpp setting {key} must be one of {string.Join(", ", allowed)}, not '{raw}'.");
    }

    private static double? Decimal(IReadOnlyDictionary<string, string> s, string key, double min)
    {
        if (Text(s, key) is not { } raw) return null;
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            double.IsNaN(value) || double.IsInfinity(value) || value < min)
            throw new InvalidOperationException($"audio.cpp setting {key} must be a number of at least {min.ToString(CultureInfo.InvariantCulture)}, not '{raw}'.");
        return value;
    }

    private static int? Int(IReadOnlyDictionary<string, string> s, string key, int min, int? max = null)
    {
        if (Text(s, key) is not { } raw) return null;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || (max is { } m && value > m))
            throw new InvalidOperationException($"audio.cpp setting {key} must be a whole number" +
                (max is { } top ? $" between {min} and {top}" : $" of at least {min}") + $", not '{raw}'.");
        return value;
    }

    private static IEnumerable<string> Lines(IReadOnlyDictionary<string, string> s, string key) =>
        Lines(Text(s, key));

    private static IEnumerable<string> Lines(string? raw) =>
        (raw ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'));

    private static string FlagName(string argument)
    {
        var end = argument.IndexOfAny(['=', ' ']);
        return end > 0 ? argument[..end] : argument;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvironmentNameRegex();
}

/// <summary>Coarse Playground interaction kind for an audio.cpp task.</summary>
public enum AudioTaskKind
{
    Task = 0,
    Speech = 1,
    Music = 2,
    Transcription = 3,
    AudioTransform = 4,
}
