using System.Security;

namespace LR.Core.Services;

/// <summary>Outcome of probing one filesystem path for a model file/folder.</summary>
public sealed record PathProbeResult(bool Available, string? Reason)
{
    public static readonly PathProbeResult Ok = new(true, null);
    public static PathProbeResult Fail(string reason) => new(false, reason);
}

/// <summary>
/// Generic filesystem availability probe for model paths. It does not assume a particular drive,
/// share or platform: missing drive roots, unmounted network mounts, inaccessible folders,
/// permission errors and slow/broken network paths all report unavailable with a short reason.
/// Remote URLs are handled by callers and are not filesystem paths.
/// </summary>
public static class ModelPathProbe
{
    public const string DefaultTimeoutReason = "Path check timed out";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    public static bool IsRemoteUrl(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
         path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
         path.StartsWith("data:", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Expands a split-GGUF path to all its shards; every other path is returned as a single item.
    /// Remote URLs and empty paths are skipped.
    /// </summary>
    public static IReadOnlyList<string> ExpandPaths(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsRemoteUrl(path))
            return Array.Empty<string>();
        try
        {
            return SplitGguf.AllShards(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new[] { path.Trim() };
        }
    }

    /// <summary>Probes a path with a bounded wait so an unreachable network share can't hang health.</summary>
    public static async Task<PathProbeResult> ProbeAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return PathProbeResult.Fail("No model path configured.");
        if (IsRemoteUrl(path))
            return PathProbeResult.Ok;

        var probe = Task.Run(() => Probe(path), CancellationToken.None);
        var timeout = Task.Delay(DefaultTimeout, ct);
        var finished = await Task.WhenAny(probe, timeout);
        if (finished != probe)
        {
            if (ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();
            return PathProbeResult.Fail(DefaultTimeoutReason);
        }
        return await probe;
    }

    /// <summary>
    /// Synchronous probe for one or more path shards. Uses GetAttributes so permission and I/O
    /// failures are distinguishable from a simple missing file; drive/mount roots are checked
    /// first so an unavailable N:/share is reported clearly and fast.
    /// </summary>
    public static PathProbeResult Probe(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return PathProbeResult.Fail("No model path configured.");
        if (IsRemoteUrl(path))
            return PathProbeResult.Ok;

        IReadOnlyList<string> shards;
        try { shards = SplitGguf.AllShards(path.Trim()); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return PathProbeResult.Fail("Invalid model path: " + ex.Message);
        }

        foreach (var shard in shards)
        {
            var result = ProbeSingle(shard);
            if (!result.Available)
                return result;
        }
        return PathProbeResult.Ok;
    }

    private static PathProbeResult ProbeSingle(string path)
    {
        try
        {
            var trimmed = path.Trim();
            var root = Path.GetPathRoot(trimmed);
            if (!string.IsNullOrEmpty(root) && root.Length > 1 && !Directory.Exists(root))
                return PathProbeResult.Fail($"Drive or mount point unavailable: {root}");

            File.GetAttributes(trimmed);
            return PathProbeResult.Ok;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return PathProbeResult.Fail("File or folder not found");
        }
        catch (UnauthorizedAccessException)
        {
            return PathProbeResult.Fail("Access denied");
        }
        catch (IOException ex)
        {
            return PathProbeResult.Fail(string.IsNullOrWhiteSpace(ex.Message) ? "I/O error accessing path" : ex.Message);
        }
        catch (SecurityException)
        {
            return PathProbeResult.Fail("Access denied");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return PathProbeResult.Fail("Invalid model path: " + ex.Message);
        }
    }
}
