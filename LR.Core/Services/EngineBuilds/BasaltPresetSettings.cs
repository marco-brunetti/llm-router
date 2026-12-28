using System.Globalization;
using System.Text.RegularExpressions;

using LR.Core.Models;

namespace LR.Core.Services.EngineBuilds;

/// <summary>
/// The Basalt settings a preset carries (in <see cref="ModelPreset.EngineSettings"/>) and how they
/// become arguments of <c>basalt serve</c>. <see cref="ModelPreset.ModelPath"/> is a single-file
/// <c>.basalt</c> pack (for example the Qwen4 Swift NVFP4 pack) on the machine that runs the server.
/// The preset's typed context and sampling fields become the server's default context and sampling;
/// engine-specific choices (KV format, drafter, vision, ...) live in this section.
/// </summary>
public static partial class BasaltPresetSettings
{
    /// <summary>KV cache format: <c>fp16</c>, <c>int8</c>, <c>nvfp4</c>, <c>k8v4</c> or <c>k8v5</c>. Blank uses the engine's default (fp16).</summary>
    public const string Kv = "basalt.kv";

    /// <summary>Default reasoning effort for requests that name none: <c>none</c>, <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c> or <c>max</c>.</summary>
    public const string ReasoningEffort = "basalt.reasoningEffort";

    /// <summary>Drafter to use: <c>dflash2</c> or <c>mtp</c>. Blank uses the pack's default (DFlash2 when present).</summary>
    public const string Drafter = "basalt.drafter";

    /// <summary>Speculative verify window (<c>--spec</c>); <c>0</c> disables drafting. Blank uses Basalt's default (8).</summary>
    public const string Spec = "basalt.spec";

    /// <summary>How the per-layer n-gram table is read: <c>direct</c> (SSD, default) or <c>ram</c>.</summary>
    public const string PleIo = "basalt.pleIo";

    /// <summary>Image input mode: <c>dynamic</c> (inside the engine, borrows expert-cache slots) or <c>cpu</c>. Blank = off.</summary>
    public const string Vision = "basalt.vision";

    /// <summary>GPU index (as <c>nvidia-smi</c> numbers them). Blank uses GPU 0.</summary>
    public const string Gpu = "basalt.gpu";

    /// <summary>Concurrent requests (<c>--max-running</c>, 1..64). Blank uses Basalt's default (1).</summary>
    public const string MaxRunning = "basalt.maxRunning";

    /// <summary>Further arguments, one token per line.</summary>
    public const string ExtraArgs = "basalt.extraArgs";

    /// <summary>Environment variables for the server, <c>NAME=value</c> per line.</summary>
    public const string Environment = "basalt.environment";

    /// <summary>The one model name every Basalt server is started under; requests are rewritten to it.</summary>
    public const string ServedModelName = "router-model";

    public static readonly IReadOnlyList<string> KvValues = ["int8", "fp16", "nvfp4", "k8v4", "k8v5"];
    public static readonly IReadOnlyList<string> ReasoningEffortValues = ["none", "low", "medium", "high", "xhigh", "max"];
    public static readonly IReadOnlyList<string> DrafterValues = ["dflash2", "mtp"];
    public static readonly IReadOnlyList<string> PleIoValues = ["direct", "ram"];
    public static readonly IReadOnlyList<string> VisionValues = ["dynamic", "cpu"];

    /// <summary>Flags the router sets itself; typing one into the extra arguments is an error.</summary>
    private static readonly HashSet<string> RouterOwnedFlags = new(StringComparer.Ordinal)
    {
        "serve", "--model", "--alias", "--host", "--port", "--kv", "--max-context", "--drafter", "--spec",
        "--ple-io", "--vision", "--gpu", "--max-running", "--temperature", "--top-p", "--top-k", "--min-p",
        "--presence-penalty", "--repetition-penalty", "--seed", "--reasoning-effort", "--health-loading",
        "--request-lines",
    };

    /// <summary>Variables a preset doesn't get to set: they'd redirect what code the runtime loads.</summary>
    private static readonly HashSet<string> ProtectedEnvironment = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "LD_PRELOAD", "LD_LIBRARY_PATH", "LD_AUDIT", "DYLD_INSERT_LIBRARIES", "DYLD_LIBRARY_PATH",
        "PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP", "VIRTUAL_ENV",
    };

    /// <summary>
    /// The arguments after the executable for <paramref name="preset"/> — <c>serve</c>, the pack,
    /// the router's served alias, the listen address/port and the preset's settings. Throws
    /// <see cref="InvalidOperationException"/> for a setting Basalt wouldn't accept.
    /// </summary>
    public static List<string> ServeArgs(ModelPreset preset, string host, int port)
    {
        if (string.IsNullOrWhiteSpace(preset.ModelPath))
            throw new InvalidOperationException("The preset has no model — set the path to a .basalt pack.");
        if (string.IsNullOrWhiteSpace(preset.Name))
            throw new InvalidOperationException("The preset needs a name; it is also the server's alias.");

        var s = preset.EngineSettings;
        var args = new List<string>
        {
            "serve", preset.ModelPath.Trim(),
            "--alias", ServedModelName,
            "--host", host,
            "--port", port.ToString(CultureInfo.InvariantCulture),
        };

        if (preset.ContextSize is > 0)
            args.AddRange(["--max-context", preset.ContextSize.Value.ToString(CultureInfo.InvariantCulture)]);
        if (preset.Temperature is { } temperature)
            args.AddRange(["--temperature", temperature.ToString(CultureInfo.InvariantCulture)]);
        if (preset.TopP is { } topP)
            args.AddRange(["--top-p", topP.ToString(CultureInfo.InvariantCulture)]);
        if (preset.TopK is { } topK)
            args.AddRange(["--top-k", topK.ToString(CultureInfo.InvariantCulture)]);
        if (preset.MinP is { } minP)
            args.AddRange(["--min-p", minP.ToString(CultureInfo.InvariantCulture)]);
        if (preset.PresencePenalty is { } presence)
            args.AddRange(["--presence-penalty", presence.ToString(CultureInfo.InvariantCulture)]);
        if (preset.RepeatPenalty is { } repeat)
            args.AddRange(["--repetition-penalty", repeat.ToString(CultureInfo.InvariantCulture)]);
        if (preset.Seed is long seed && seed >= 0)
            args.AddRange(["--seed", seed.ToString(CultureInfo.InvariantCulture)]);

        if (OneOf(s, Kv, KvValues) is { } kv) args.AddRange(["--kv", kv]);
        if (OneOf(s, ReasoningEffort, ReasoningEffortValues) is { } effort)
            args.AddRange(["--reasoning-effort", effort]);
        if (OneOf(s, Drafter, DrafterValues) is { } drafter) args.AddRange(["--drafter", drafter]);
        if (Int(s, Spec, min: 0) is { } spec) args.AddRange(["--spec", Str(spec)]);
        if (OneOf(s, PleIo, PleIoValues) is { } pleIo) args.AddRange(["--ple-io", pleIo]);
        if (OneOf(s, Vision, VisionValues) is { } vision) args.AddRange(["--vision", vision]);
        if (Int(s, Gpu, min: 0) is { } gpu) args.AddRange(["--gpu", Str(gpu)]);
        if (Int(s, MaxRunning, min: 1, max: 64) is { } maxRunning)
            args.AddRange(["--max-running", Str(maxRunning)]);

        // The router asks for per-request summary lines so ServerLogs shows timing details, and
        // makes /health answer 503 during the model load so its readiness check can't pass early.
        args.AddRange(["--request-lines", "--health-loading", "503"]);

        foreach (var arg in Lines(s, ExtraArgs))
        {
            var end = arg.IndexOfAny(['=', ' ']);
            var flag = end > 0 ? arg[..end] : arg;
            if (RouterOwnedFlags.Contains(flag))
                throw new InvalidOperationException($"{flag} is set by the router; remove it from the extra arguments.");
            args.Add(arg);
        }
        return args;
    }

    /// <summary>The preset's environment variables. Throws <see cref="InvalidOperationException"/> for a malformed or protected one.</summary>
    public static Dictionary<string, string> EnvironmentOf(ModelPreset preset)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Lines(preset.EngineSettings, Environment))
        {
            var separator = line.IndexOf('=');
            var name = separator > 0 ? line[..separator].Trim() : "";
            if (!EnvironmentNameRegex().IsMatch(name))
                throw new InvalidOperationException($"Basalt environment line '{line}' must look like NAME=value.");
            if (ProtectedEnvironment.Contains(name))
                throw new InvalidOperationException($"{name} can't be set for a Basalt server.");
            result[name] = line[(separator + 1)..];
        }
        return result;
    }

    private static string Str(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string? Text(IReadOnlyDictionary<string, string> s, string key) =>
        s.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw) ? raw.Trim() : null;

    private static IEnumerable<string> Lines(IReadOnlyDictionary<string, string> s, string key) =>
        (Text(s, key) ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'));

    private static string? OneOf(IReadOnlyDictionary<string, string> s, string key, IReadOnlyList<string> allowed)
    {
        if (Text(s, key) is not { } raw)
            return null;
        return allowed.FirstOrDefault(a => string.Equals(a, raw, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Basalt setting {key} must be one of {string.Join(", ", allowed)}, not '{raw}'.");
    }

    private static int? Int(IReadOnlyDictionary<string, string> s, string key, int min, int? max = null)
    {
        if (Text(s, key) is not { } raw)
            return null;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || (max is { } m && value > m))
            throw new InvalidOperationException($"Basalt setting {key} must be a whole number" +
                (max is { } top ? $" between {min} and {top}" : $" of at least {min}") + $", not '{raw}'.");
        return value;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvironmentNameRegex();
}
