using System.Text.Json.Nodes;

using LR.Core.Services;

namespace LR.Application.Services;

/// <summary>
/// Host-side bridge for the Guided Development client-install dashboard buttons. Runs only the
/// fixed managed installer command (never a shell or user-supplied arguments) from the local
/// repository checkout, with client names restricted to the supported set.
/// </summary>
public sealed class DevelopmentHostInstaller
{
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<DevelopmentHostInstaller> _logger;
    private static readonly HashSet<string> AllowedClients = new(StringComparer.Ordinal) { "opencode", "codex" };

    public DevelopmentHostInstaller(IWebHostEnvironment env, ILogger<DevelopmentHostInstaller> logger)
    {
        _env = env;
        _logger = logger;
    }

    public bool Available => ResolveRepoRoot() is not null;

    public async Task<JsonObject> InstallClientAsync(string client, CancellationToken ct)
    {
        var normalized = (client ?? "").Trim().ToLowerInvariant();
        if (!AllowedClients.Contains(normalized))
            return new JsonObject { ["ok"] = false, ["client"] = normalized, ["error"] = "unsupported_client" };
        var repoRoot = ResolveRepoRoot();
        if (repoRoot is null)
            return new JsonObject { ["ok"] = false, ["client"] = normalized, ["error"] = "host_cli_not_found" };
        var script = Path.Combine(repoRoot, "scripts", "guided.py");
        if (!File.Exists(script))
            return new JsonObject { ["ok"] = false, ["client"] = normalized, ["error"] = "host_cli_not_found" };
        var python = ResolvePython();
        var args = new List<string>
        {
            script, "install", "--client", normalized, "--teacher-guidance", "--plugins", "--yes"
        };
        var output = new List<string>();
        object gate = new();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        LR.Core.Services.ProcessRunner.Result run;
        try
        {
            run = await ProcessRunner.RunAsync(
                python,
                args,
                repoRoot,
                null,
                line =>
                {
                    lock (gate) output.Add(line);
                    return Task.CompletedTask;
                },
                timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new JsonObject { ["ok"] = false, ["client"] = normalized, ["error"] = "install_timeout" };
        }
        string text;
        lock (gate) text = string.Join("\n", output).Trim();
        if (run.Cancelled)
            return new JsonObject { ["ok"] = false, ["client"] = normalized, ["error"] = "install_cancelled" };
        JsonObject? parsed = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(text))
                parsed = JsonNode.Parse(text) as JsonObject;
        }
        catch
        {
            parsed = null;
        }
        if (parsed is null)
        {
            _logger.LogWarning("Guided client install failed for {Client}: exit={Exit}, output tail={Tail}",
                normalized, run.ExitCode, text.Length > 500 ? text[^500..] : text);
            return new JsonObject
            {
                ["ok"] = false,
                ["client"] = normalized,
                ["error"] = "install_failed",
                ["detail"] = run.ExitCode == 0 ? "installer returned invalid JSON" : text.Length > 800 ? text[^800..] : text
            };
        }
        var clientResult = parsed["clients"]?[normalized] as JsonObject;
        var clientOk = clientResult?["ok"]?.GetValue<bool>() ?? false;
        var verificationOk = parsed["verification"]?["ok"]?.GetValue<bool>() ?? true;
        var plugin = clientResult?["plugin"] as JsonObject;
        var pluginError = plugin?["error"]?.GetValue<string>();
        var ok = run.ExitCode == 0 && clientOk && verificationOk && string.IsNullOrWhiteSpace(pluginError);
        var result = new JsonObject
        {
            ["ok"] = ok,
            ["client"] = normalized,
            ["actions"] = clientResult?["actions"]?.DeepClone() ?? new JsonArray(),
            ["verification"] = parsed["verification"]?.DeepClone() ?? new JsonObject(),
            ["refreshRequired"] = parsed["refreshRequired"]?.DeepClone() ?? false,
            ["refreshInstructions"] = parsed["refreshInstructions"]?.GetValue<string>() ?? "",
            ["loadedBridgeVersions"] = parsed["loadedBridgeVersions"]?.DeepClone() ?? new JsonArray(),
            ["staleCodexProcessCount"] = parsed["staleCodexProcessCount"]?.DeepClone(),
            ["loadedBridgeProcessCount"] = parsed["loadedBridgeProcessCount"]?.DeepClone(),
            ["loadedVersionMismatch"] = parsed["loadedVersionMismatch"]?.DeepClone() ?? false,
        };
        if (clientResult?["backup"] is JsonValue backup && backup.TryGetValue<string>(out var backupPath))
            result["backup"] = backupPath;
        if (plugin is not null)
            result["plugin"] = plugin.DeepClone();
        if (!ok)
        {
            result["error"] = pluginError ?? (clientResult?["error"]?.GetValue<string>() ?? "install_failed");
            if (!verificationOk) result["error"] = "verification_failed";
        }
        return result;
    }

    private static string ResolvePython()
    {
        var configured = Environment.GetEnvironmentVariable("LR_GUIDED_PYTHON");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        if (File.Exists("/usr/bin/python3")) return "/usr/bin/python3";
        return "python3";
    }

    private string? ResolveRepoRoot()
    {
        var candidates = new List<string>();
        var configured = Environment.GetEnvironmentVariable("LR_GUIDED_REPO_ROOT");
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
        foreach (var start in new[] { _env.ContentRootPath, AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            try
            {
                var dir = new DirectoryInfo(start);
                for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
                    candidates.Add(dir.FullName);
            }
            catch
            {
                // ignore invalid candidate roots
            }
        }
        foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            try
            {
                var root = Path.GetFullPath(candidate);
                var script = Path.Combine(root, "scripts", "guided.py");
                var package = Path.Combine(root, "guided", "guided_dev");
                if (File.Exists(script) && Directory.Exists(package)) return root;
            }
            catch
            {
                // keep searching
            }
        }
        return null;
    }
}
