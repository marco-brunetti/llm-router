using System.Globalization;
using System.Text.RegularExpressions;

using LR.Core.Models;

namespace LR.Core.Services.EngineBuilds;

/// <summary>
/// Settings for the Transformers engine, stored in <see cref="ModelPreset.EngineSettings"/>.
/// The preset's typed context/sampling fields are used where they exist; this section adds the
/// Python runtime choices (device, dtype, chat-template thinking, remote-code trust).
/// </summary>
public static partial class TransformersPresetSettings
{
    public const string Device = "transformers.device";
    public const string Dtype = "transformers.dtype";
    public const string EnableThinking = "transformers.enableThinking";
    public const string TrustRemoteCode = "transformers.trustRemoteCode";
    public const string MaxConcurrent = "transformers.maxConcurrent";
    public const string ExtraArgs = "transformers.extraArgs";
    public const string Environment = "transformers.environment";

    /// <summary>
    /// Optional guidance appended to the request's system message (or added as one when the request
    /// has none). Small models often need a rule stated up front, e.g. how tool paths are resolved.
    /// </summary>
    public const string SystemPromptAddendum = "transformers.systemPromptAddendum";

    public static readonly IReadOnlyList<string> DeviceValues = ["auto", "cpu", "cuda"];
    public static readonly IReadOnlyList<string> DtypeValues = ["float32", "bfloat16", "float16"];

    private static readonly HashSet<string> RouterOwnedFlags = new(StringComparer.Ordinal)
    {
        "--model", "--host", "--port", "--served-name", "--ctx", "--system-prompt-addendum",
    };

    /// <summary>
    /// Arguments after <c>serve.py</c>, including the listen address/port. The wrapper is launched
    /// from the install folder, so the script path itself is added by the provider.
    /// </summary>
    public static List<string> ServeArgs(ModelPreset preset, string host, int port)
    {
        if (string.IsNullOrWhiteSpace(preset.ModelPath))
            throw new InvalidOperationException("The preset has no model folder — set a local Hugging Face model path.");
        if (string.IsNullOrWhiteSpace(preset.Name))
            throw new InvalidOperationException("The preset needs a name; it is also the served model name.");

        var s = preset.EngineSettings;
        var args = new List<string>
        {
            "--model", preset.ModelPath.Trim(),
            "--host", host,
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--served-name", preset.Name,
            "--ctx", (preset.ContextSize is > 0 ? preset.ContextSize.Value : 32768).ToString(CultureInfo.InvariantCulture),
        };

        if (preset.PredictN is > 0)
            args.AddRange(["--max-new-tokens", preset.PredictN.Value.ToString(CultureInfo.InvariantCulture)]);
        if (preset.Temperature is { } temperature)
            args.AddRange(["--temperature", temperature.ToString(CultureInfo.InvariantCulture)]);
        if (preset.TopP is { } topP)
            args.AddRange(["--top-p", topP.ToString(CultureInfo.InvariantCulture)]);

        var device = Text(s, Device) ?? "auto";
        if (!DeviceValues.Contains(device, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Transformers device must be one of {string.Join(", ", DeviceValues)}, not '{device}'.");
        args.AddRange(["--device", device.ToLowerInvariant()]);

        var dtype = Text(s, Dtype) ?? "float32";
        if (!DtypeValues.Contains(dtype, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Transformers dtype must be one of {string.Join(", ", DtypeValues)}, not '{dtype}'.");
        args.AddRange(["--dtype", dtype.ToLowerInvariant()]);

        args.Add(Flag(s, EnableThinking, defaultValue: true) ? "--enable-thinking" : "--no-enable-thinking");
        args.Add(Flag(s, TrustRemoteCode, defaultValue: true) ? "--trust-remote-code" : "--no-trust-remote-code");

        var maxConcurrent = Int(s, MaxConcurrent) ?? 1;
        if (maxConcurrent < 1)
            throw new InvalidOperationException("Transformers max concurrent requests must be at least 1.");
        args.AddRange(["--max-concurrent", maxConcurrent.ToString(CultureInfo.InvariantCulture)]);

        if (Text(s, SystemPromptAddendum) is { } addendum)
            args.AddRange(["--system-prompt-addendum", addendum]);

        foreach (var extra in Lines(Text(s, ExtraArgs)))
        {
            var flag = FlagName(extra);
            if (RouterOwnedFlags.Contains(flag))
                throw new InvalidOperationException($"Remove {flag} from the extra arguments: the engine sets it itself.");
            args.Add(extra);
        }

        return args;
    }

    public static Dictionary<string, string> EnvironmentOf(ModelPreset preset)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Lines(Text(preset.EngineSettings, Environment)))
        {
            var separator = line.IndexOf('=');
            var name = separator > 0 ? line[..separator].Trim() : "";
            if (!EnvironmentNameRegex().IsMatch(name))
                throw new InvalidOperationException($"Transformers environment line '{line}' must look like NAME=value.");
            result[name] = line[(separator + 1)..];
        }
        return result;
    }

    public static int? MaxConcurrentOf(ModelPreset preset) => Int(preset.EngineSettings, MaxConcurrent) ?? 1;

    private static string? Text(IReadOnlyDictionary<string, string> settings, string key) =>
        settings.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw) ? raw.Trim() : null;

    private static bool Flag(IReadOnlyDictionary<string, string> settings, string key, bool defaultValue) =>
        settings.TryGetValue(key, out var raw) && bool.TryParse(raw, out var value) ? value : defaultValue;

    private static int? Int(IReadOnlyDictionary<string, string> settings, string key) =>
        settings.TryGetValue(key, out var raw)
        && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static IEnumerable<string> Lines(string? raw) =>
        (raw ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string FlagName(string argument)
    {
        var end = argument.IndexOfAny(['=', ' ']);
        return end > 0 ? argument[..end] : argument;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvironmentNameRegex();
}
