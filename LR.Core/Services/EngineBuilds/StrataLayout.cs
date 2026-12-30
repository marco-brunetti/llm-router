using System.Text.Json;
using System.Text.RegularExpressions;

namespace LR.Core.Services.EngineBuilds;

/// <summary>
/// What a Strata checkout (github.com/Niko1221/Strata) looks like on disk, and how to read its
/// versions — shared by the Strata provider (launching it) and the engine-build registry
/// (tracking and updating it). Everything here is read-only and best-effort.
/// </summary>
public static partial class StrataLayout
{
    /// <summary>The frontend script, relative to the checkout.</summary>
    public static readonly string ServerScriptRelativePath = Path.Combine("serve", "server.py");

    /// <summary>Strata's setup/update script, relative to the checkout.</summary>
    public const string SetupScript = "setup.py";

    /// <summary>The Python interpreter Strata's setup creates, relative to the checkout.</summary>
    public static string PythonRelativePath => OperatingSystem.IsWindows()
        ? Path.Combine(".venv", "Scripts", "python.exe")
        : Path.Combine(".venv", "bin", "python");

    /// <summary>The script a user runs for first-time setup on this OS.</summary>
    public static string FirstTimeSetupCommand => OperatingSystem.IsWindows() ? "START-HERE.bat" : "./setup.sh";

    public static string PythonPath(string checkout) => Path.Combine(checkout, PythonRelativePath);

    /// <summary>True if <paramref name="folder"/> contains Strata's sources.</summary>
    public static bool IsCheckout(string folder) =>
        File.Exists(Path.Combine(folder, ServerScriptRelativePath)) && File.Exists(Path.Combine(folder, SetupScript));

    /// <summary>
    /// True if the checkout can run: its <c>.venv</c> exists and an engine is installed. (On Linux there
    /// are no ready-made engines; Strata's setup compiles one the first time a model is prepared.)
    /// </summary>
    public static bool IsSetUp(string folder) =>
        IsCheckout(folder) && File.Exists(PythonPath(folder)) && (InstalledEngine(folder) is not null || !OperatingSystem.IsWindows());

    /// <summary>The engine executable's name on this OS.</summary>
    public static string EngineExecutable => OperatingSystem.IsWindows() ? "strata.exe" : "strata";

    /// <summary>The checkout folder an engine variant is installed in, where Strata's setup looks for it.</summary>
    public static string EngineFolder(StrataEngineVariant variant) => variant == StrataEngineVariant.Cuda12 ? "engine-cuda12" : "engine";

    /// <summary>The engine installed in <paramref name="checkout"/>, if any (<c>engine/</c> first, as Strata's setup prefers it).</summary>
    public static StrataEngineVariant? InstalledEngine(string checkout)
    {
        if (File.Exists(Path.Combine(checkout, "engine", EngineExecutable)))
            return string.Equals(ReadBuildInfo(Path.Combine(checkout, "engine"), "backend"), "hip", StringComparison.OrdinalIgnoreCase)
                ? StrataEngineVariant.Hip
                : StrataEngineVariant.Cuda;
        if (File.Exists(Path.Combine(checkout, "engine-cuda12", EngineExecutable)))
            return StrataEngineVariant.Cuda12;
        return null;
    }

    /// <summary>The <c>setup.py</c> flags that make it use (rather than replace) an installed engine variant.</summary>
    public static IReadOnlyList<string> SetupFlags(StrataEngineVariant? variant) => variant switch
    {
        StrataEngineVariant.Cuda12 => ["--cuda", "12"],
        StrataEngineVariant.Hip => ["--backend", "hip"],
        _ => [],
    };

    /// <summary>True for Strata's release tags (<c>v0.1.41</c>, <c>v0.1.40.4</c>).</summary>
    public static bool IsReleaseTag(string tag) => ReleaseTagRegex().IsMatch(tag);

    /// <summary>The version the sources build — <c>project(strata VERSION x.y.z)</c> in CMakeLists.txt.</summary>
    public static string? ReadSourceVersion(string folder)
    {
        try
        {
            var match = CMakeVersionRegex().Match(File.ReadAllText(Path.Combine(folder, "CMakeLists.txt")));
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The installed engine binary's version from <c>engine/BUILD.json</c>. Can lag the source
    /// version: Strata keeps the previous engine when compiling a newer one fails.
    /// </summary>
    public static string? ReadEngineVersion(string folder) =>
        InstalledEngine(folder) is { } variant ? ReadBuildInfo(Path.Combine(folder, EngineFolder(variant)), "version") : null;

    /// <summary>A string field of an engine folder's <c>BUILD.json</c>, or null.</summary>
    private static string? ReadBuildInfo(string engineFolder, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(engineFolder, "BUILD.json")));
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"project\(\s*strata\s+VERSION\s+([\d.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CMakeVersionRegex();

    [GeneratedRegex(@"^v\d+(\.\d+){1,3}$")]
    private static partial Regex ReleaseTagRegex();
}

/// <summary>Strata's ready-made engine builds (one per release asset).</summary>
public enum StrataEngineVariant
{
    /// <summary>The default NVIDIA build (CUDA 13), in <c>engine/</c>.</summary>
    Cuda,

    /// <summary>The experimental CUDA 12 build for older drivers, in <c>engine-cuda12/</c>.</summary>
    Cuda12,

    /// <summary>The AMD build (HIP/ROCm), in <c>engine/</c>.</summary>
    Hip,
}
