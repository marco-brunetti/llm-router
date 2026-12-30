using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Helpers shared by the router and agents for engine builds: workspace paths, install naming and
/// folder mirroring/sizing. The agents run the actual build/install pipelines.
/// </summary>
public class EngineBuildService
{
    private readonly IEngineBuildSettingsService _settings;

    public EngineBuildService(IEngineBuildSettingsService settings)
    {
        _settings = settings;
    }

    /// <summary>The staging folder for a build's transient files and its <c>build.log</c>.</summary>
    public async Task<string?> GetWorkRootAsync(Guid buildId)
    {
        var settings = await _settings.GetAsync();
        return Path.Combine(WorkspaceRoot(settings), ".work", buildId.ToString("N"));
    }

    /// <summary>
    /// The configured build workspace, or — when neither an install root nor a workspace is set
    /// (e.g. only Strata checkouts are tracked, which live wherever the user put them) — a folder
    /// next to the app, so jobs still have somewhere to keep their logs.
    /// </summary>
    private static string WorkspaceRoot(EngineBuildSettings settings) =>
        string.IsNullOrWhiteSpace(settings.InstallRootFolder) && string.IsNullOrWhiteSpace(settings.BuildWorkspaceFolder)
            ? Path.Combine(AppContext.BaseDirectory, "data", "engine-builds")
            : settings.ResolveWorkspaceRoot();

    public static string VllmBuildName(string tag, BackendType backend) =>
        $"vLLM {tag} ({(backend == BackendType.Sycl ? "Intel XPU, Docker" : backend.ToString())})";

    /// <summary>How a recipe's name appears at the end of a source build's folder name.</summary>
    public static string RecipeSlug(string recipeName) => SanitizeFolder(recipeName).Replace(' ', '-').ToLowerInvariant();

    private static string SanitizeFolder(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '-');
        return name;
    }

    public static long? TryGetDirectorySize(string dir)
    {
        try
        {
            return new DirectoryInfo(dir)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(f => f.Length);
        }
        catch { return null; }
    }

    /// <summary>
    /// Makes <paramref name="dest"/> match <paramref name="source"/>: every file is copied over
    /// (overwriting), then anything left in <paramref name="dest"/> that isn't in
    /// <paramref name="source"/> is removed — so a renamed or dropped binary from the previous
    /// version doesn't linger. The folder itself (the path servers bind to) is kept.
    /// </summary>
    public static void MirrorDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);

        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(source, dir)));

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dest, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }

        foreach (var file in Directory.GetFiles(dest, "*", SearchOption.AllDirectories))
        {
            if (!File.Exists(Path.Combine(source, Path.GetRelativePath(dest, file))))
                File.Delete(file);
        }

        // Deepest-first so a pruned parent is already empty by the time we reach it.
        foreach (var dir in Directory.GetDirectories(dest, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            if (!Directory.Exists(Path.Combine(source, Path.GetRelativePath(dest, dir))) &&
                !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
    }
}
