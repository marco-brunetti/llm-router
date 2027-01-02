using System.Text;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using LR.Application.Agents;
using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.Development;

namespace LR.Application.Services.Assistant;

public enum AssistantToolRisk
{
    Read,
    Write,
}

public sealed class AssistantToolContext
{
    public required IServiceProvider Services { get; init; }
    public required string ConversationId { get; init; }
    public required string Mode { get; init; }
    public required string ModelSource { get; init; }
    public string? PagePath { get; init; }
    public string? RemoteIp { get; init; }
}

public sealed record AssistantToolResult(
    bool Ok,
    string Content,
    string? Summary = null,
    string? TargetType = null,
    string? TargetName = null);

public sealed record AssistantToolPreview(
    bool Ok,
    string Error,
    string Summary,
    string? Details = null,
    string? TargetType = null,
    string? TargetName = null);

public sealed class AssistantToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required AssistantToolRisk Risk { get; init; }
    public required JsonElement ParametersSchema { get; init; }
    public required Func<AssistantToolContext, JsonElement, CancellationToken, Task<AssistantToolResult>> Execute { get; init; }
    public Func<AssistantToolContext, JsonElement, CancellationToken, Task<AssistantToolPreview>>? Prepare { get; init; }
}

public sealed class AssistantToolRegistry
{
    private readonly Dictionary<string, AssistantToolDefinition> _tools;

    public AssistantToolRegistry()
    {
        _tools = AssistantToolDefinitions.Build().ToDictionary(t => t.Name, StringComparer.Ordinal);
    }

    public IReadOnlyCollection<AssistantToolDefinition> All => _tools.Values;

    public AssistantToolDefinition? Get(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : _tools.GetValueOrDefault(name.Trim());

    public IReadOnlyList<AssistantToolDefinition> ForMode(string mode) =>
        string.Equals(mode, "write", StringComparison.OrdinalIgnoreCase)
            ? _tools.Values.ToList()
            : _tools.Values.Where(t => t.Risk == AssistantToolRisk.Read).ToList();
}

internal static class AssistantToolDefinitions
{
    public static IEnumerable<AssistantToolDefinition> Build()
    {
        // ---------- READ TOOLS ----------
        yield return Def("get_router_overview",
            "Get a concise overview of router health: server counts/status, presets availability, nodes, queue depth and gateway settings summary.",
            AssistantToolRisk.Read, """{"type":"object","properties":{},"additionalProperties":false}""",
            ReadOverview);

        yield return Def("list_servers",
            "List all server instances with id, name, engine, status, enabled flag, active preset, port, node, memory group and priority. Supports optional name filter.",
            AssistantToolRisk.Read, """{"type":"object","properties":{"query":{"type":"string","description":"Optional case-insensitive substring filter on server name or engine"}},"additionalProperties":false}""",
            ListServers);

        yield return Def("get_server",
            "Get full details for one server instance (status, config, active preset, recent log entries, start command) by id or exact name.",
            AssistantToolRisk.Read, """{"type":"object","properties":{"server":{"type":"string","description":"Server name or id"},"id":{"type":"string","description":"Server GUID"}},"additionalProperties":false}""",
            GetServer);

        yield return Def("list_presets",
            "List model presets with id, name, server, context size, availability, admission class, priority and aliases. Filter by server, model name query, or availability.",
            AssistantToolRisk.Read, """{"type":"object","properties":{"server":{"type":"string","description":"Optional server name or id"},"query":{"type":"string","description":"Optional substring match on preset name/aliases"},"only_available":{"type":"boolean","description":"Return only available presets"}},"additionalProperties":false}""",
            ListPresets);

        yield return Def("get_preset",
            "Get detailed configuration for one preset (by id or name, optional server disambiguation): model path/availability, context, sampling, offload/engine flags, priority, admission class, fallback, server.",
            AssistantToolRisk.Read, """{"type":"object","properties":{"preset":{"type":"string","description":"Preset name/alias or id"},"presetId":{"type":"string","description":"Preset GUID"},"server":{"type":"string","description":"Optional server name or id"}},"additionalProperties":false}""",
            GetPreset);

        yield return Def("list_models",
            "List registered local model files in the model library with name, path, status, format and size. Optional substring filter.",
            AssistantToolRisk.Read, """{"type":"object","properties":{"query":{"type":"string","description":"Optional substring match on model name or path"}},"additionalProperties":false}""",
            ListModels);

        yield return Def("list_agents",
            "List remote agent nodes with state (online/offline/standby/moving), enabled flag, OS, version, host and last seen time. Never returns secrets/tokens.",
            AssistantToolRisk.Read, """{"type":"object","properties":{},"additionalProperties":false}""",
            ListAgents);

        yield return Def("get_settings",
            "Get safe, non-secret gateway settings (request logging flags, queue limits/timeouts, RequireApiKey, routing port, model library root).",
            AssistantToolRisk.Read, """{"type":"object","properties":{},"additionalProperties":false}""",
            GetSettings);

        yield return Def("get_recent_errors",
            "Get recent server error/warning log lines, server last-error messages and unavailable presets (redacted, bounded).",
            AssistantToolRisk.Read, """{"type":"object","properties":{"limit":{"type":"integer","description":"Number of log rows to return (1-30, default 10)","minimum":1,"maximum":30}},"additionalProperties":false}""",
            GetRecentErrors);

        yield return Def("get_stats",
            "Get recent request statistics (request/error counts, average latency, prompt/generated tokens) over the last N hours (1-168, default 24).",
            AssistantToolRisk.Read, """{"type":"object","properties":{"hours":{"type":"integer","description":"Lookback window in hours (default 24, max 168)","minimum":1,"maximum":168}},"additionalProperties":false}""",
            GetStats);

        yield return Def("get_benchmarks_summary",
            "Get a summary of the benchmark registry: availability, number of cases/profiles/runs/evaluations and evaluation ids.",
            AssistantToolRisk.Read, """{"type":"object","properties":{},"additionalProperties":false}""",
            GetBenchmarksSummary);

        yield return Def("get_help",
            "Get the dashboard help map: pages/routes, what each page is for, and where configuration lives. Optional query filters topics.",
            AssistantToolRisk.Read, """{"type":"object","properties":{"query":{"type":"string","description":"Optional keyword filter"}},"additionalProperties":false}""",
            GetHelp);

        yield return Def("search_source",
            "Search the router/repo source code and documentation (read-only) for a literal string (case-insensitive by default) or regex. Returns virtual file:line matches; use read_source_file to inspect surrounding lines.",
            AssistantToolRisk.Read, """
                {"type":"object","properties":{
                  "query":{"type":"string","description":"Text (or .NET regex when regex=true) to search for"},
                  "path":{"type":"string","description":"Optional virtual subpath from a previous result, e.g. 'llm-router/LR.Application/Services' or 'ai-balancer/docs'"},
                  "regex":{"type":"boolean","description":"Treat query as a .NET regular expression (default false)"},
                  "case_sensitive":{"type":"boolean","description":"Case-sensitive search (default false)"},
                  "max_results":{"type":"integer","minimum":1,"maximum":50,"description":"Maximum matches (default 20)"}
                },"required":["query"],"additionalProperties":false}
                """,
            SearchSource);

        yield return Def("read_source_file",
            "Read a bounded range of lines from a source/document file returned by search_source/find_source_files (read-only). Paths are virtual like 'llm-router/LR.Application/Program.cs'.",
            AssistantToolRisk.Read, """
                {"type":"object","properties":{
                  "path":{"type":"string","description":"Virtual path from a search result, e.g. 'llm-router/LR.Application/Program.cs'"},
                  "start_line":{"type":"integer","minimum":1,"description":"1-based first line (default 1)"},
                  "max_lines":{"type":"integer","minimum":1,"maximum":200,"description":"Number of lines to return (default 80, max 200)"}
                },"required":["path"],"additionalProperties":false}
                """,
            ReadSourceFile);

        yield return Def("find_source_files",
            "Find source/document files by filename substring and optional virtual subpath (read-only). Returns virtual paths for use with read_source_file.",
            AssistantToolRisk.Read, """
                {"type":"object","properties":{
                  "query":{"type":"string","description":"Optional filename substring filter"},
                  "path":{"type":"string","description":"Optional virtual subpath, e.g. 'llm-router/LR.Application'"},
                  "max_results":{"type":"integer","minimum":1,"maximum":100,"description":"Maximum files (default 40)"}
                },"additionalProperties":false}
                """,
            FindSourceFiles);

        // ---------- WRITE TOOLS ----------
        yield return Def("start_server",
            "Start a stopped/errored server (optionally selecting a preset). Requires Read + write mode and user confirmation.",
            AssistantToolRisk.Write, """{"type":"object","properties":{"server":{"type":"string","description":"Server name or id"},"id":{"type":"string","description":"Server GUID"},"preset":{"type":"string","description":"Optional preset name/alias or id to make active before starting"}},"additionalProperties":false}""",
            StartServer, PrepareStartServer);

        yield return Def("stop_server",
            "Stop a running (or errored) server. Requires Read + write mode and user confirmation.",
            AssistantToolRisk.Write, """{"type":"object","properties":{"server":{"type":"string","description":"Server name or id"},"id":{"type":"string","description":"Server GUID"}},"additionalProperties":false}""",
            StopServer, PrepareStopServer);

        yield return Def("restart_server",
            "Restart a server (live-swap if it is running), optionally with a different preset; starts it if stopped. Requires Read + write mode and confirmation.",
            AssistantToolRisk.Write, """{"type":"object","properties":{"server":{"type":"string","description":"Server name or id"},"id":{"type":"string","description":"Server GUID"},"preset":{"type":"string","description":"Optional preset name/alias or id; defaults to the current active preset"}},"additionalProperties":false}""",
            RestartServer, PrepareRestartServer);

        yield return Def("switch_active_preset",
            "Make a preset active on a server; performs a live-swap/restart if running, or starts it if idle. Requires Read + write mode and confirmation.",
            AssistantToolRisk.Write, """{"type":"object","properties":{"server":{"type":"string","description":"Server name or id"},"id":{"type":"string","description":"Server GUID"},"preset":{"type":"string","description":"Preset name/alias or id"}},"required":["preset"],"additionalProperties":false}""",
            SwitchActivePreset, PrepareSwitchActivePreset);

        yield return Def("enable_server",
            "Enable a disabled server for inference. Requires Read + write mode and user confirmation.",
            AssistantToolRisk.Write, """{"type":"object","properties":{"server":{"type":"string","description":"Server name or id"},"id":{"type":"string","description":"Server GUID"}},"additionalProperties":false}""",
            EnableServer, PrepareEnableServer);

        yield return Def("disable_server",
            "Disable a server for new inference; optionally stop it after in-flight requests drain. Requires Read + write mode and user confirmation.",
            AssistantToolRisk.Write, """{"type":"object","properties":{"server":{"type":"string","description":"Server name or id"},"id":{"type":"string","description":"Server GUID"},"stop":{"type":"boolean","description":"True to stop after in-flight requests drain; false to leave running without new inference"},"reason":{"type":"string","description":"Optional short reason shown in server logs"}},"additionalProperties":false}""",
            DisableServer, PrepareDisableServer);

        yield return Def("update_preset_fields",
            "Update allowlisted configuration fields on a preset (does not delete the preset; takes effect on next start/restart). Requires Read + write mode and user confirmation.",
            AssistantToolRisk.Write, """
                {"type":"object","properties":{
                  "preset":{"type":"string","description":"Preset name/alias or id"},
                  "presetId":{"type":"string","description":"Preset GUID"},
                  "server":{"type":"string","description":"Optional server name/id for disambiguation"},
                  "fields":{"type":"object","description":"Fields to update","properties":{
                    "contextSize":{"type":"integer","minimum":256,"maximum":2097152},
                    "temperature":{"type":"number","minimum":0,"maximum":5},
                    "topP":{"type":"number","minimum":0,"maximum":1},
                    "topK":{"type":"integer","minimum":0,"maximum":1000},
                    "minP":{"type":"number","minimum":0,"maximum":1},
                    "repeatPenalty":{"type":"number","minimum":0,"maximum":5},
                    "priority":{"type":"integer","minimum":-1000,"maximum":1000},
                    "memoryEstimateMb":{"type":"integer","minimum":0,"maximum":200000},
                    "idleUnloadMinutes":{"type":"integer","minimum":0,"maximum":10080},
                    "keepLoaded":{"type":"boolean"},
                    "admissionClass":{"type":"string","enum":["Resident","Offload","Batch"]}
                  },"additionalProperties":false}
                },"required":["fields"],"additionalProperties":false}
                """,
            UpdatePresetFields, PrepareUpdatePresetFields);
    }

    private static AssistantToolDefinition Def(
        string name, string description, AssistantToolRisk risk, string schemaJson,
        Func<AssistantToolContext, JsonElement, CancellationToken, Task<AssistantToolResult>> execute,
        Func<AssistantToolContext, JsonElement, CancellationToken, Task<AssistantToolPreview>>? prepare = null)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        return new AssistantToolDefinition
        {
            Name = name,
            Description = description,
            Risk = risk,
            ParametersSchema = doc.RootElement.Clone(),
            Execute = execute,
            Prepare = prepare,
        };
    }

    // ---------- helpers ----------

    private static string? Str(JsonElement args, string name, out bool present)
    {
        present = args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out _);
        if (!present) return null;
        if (!args.TryGetProperty(name, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
    }

    private static int? Int(JsonElement args, string name, out bool present)
    {
        present = args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out _);
        if (!present) return null;
        if (!args.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        return null;
    }

    private static bool? Bool(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null;
    }

    private static string Short(string? value, int max = 300) =>
        string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= max ? value : value[..max] + "…");

    private static async Task<(ServerInstance? Server, string? Error)> ResolveServerAsync(LRDbContext db, JsonElement args, CancellationToken ct)
    {
        var idRaw = Str(args, "id", out _);
        var serverRaw = Str(args, "server", out _);
        if (string.IsNullOrWhiteSpace(idRaw)) idRaw = serverRaw;
        if (string.IsNullOrWhiteSpace(idRaw)) return (null, "Provide 'server' (name or id) or 'id'.");

        if (Guid.TryParse(idRaw, out var id))
        {
            var byId = await db.ServerInstances.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
            return byId is null ? (null, $"Server '{id}' not found.") : (byId, null);
        }
        if (Guid.TryParse(serverRaw, out var sid))
        {
            var byId = await db.ServerInstances.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid, ct);
            return byId is null ? (null, $"Server '{sid}' not found.") : (byId, null);
        }
        var matches = await db.ServerInstances.AsNoTracking()
            .Where(s => s.Name.ToLower() == idRaw.ToLower()).ToListAsync(ct);
        if (matches.Count == 0)
        {
            var all = await db.ServerInstances.AsNoTracking().Select(s => s.Name).ToListAsync(ct);
            return (null, $"Server '{idRaw}' not found. Known servers: {string.Join(", ", all.OrderBy(n => n))}.");
        }
        if (matches.Count > 1)
            return (null, $"Server name '{idRaw}' is ambiguous; use its id.");
        return (matches[0], null);
    }

    private static async Task<(ModelPreset? Preset, ServerInstance? Server, string? Error)> ResolvePresetAsync(
        LRDbContext db, JsonElement args, CancellationToken ct, bool required = true)
    {
        var presetRaw = Str(args, "preset", out _);
        var presetIdRaw = Str(args, "presetId", out _);
        var serverRaw = Str(args, "server", out _);
        ServerInstance? serverFilter = null;
        if (!string.IsNullOrWhiteSpace(serverRaw))
        {
            var (server, serverErr) = await ResolveServerAsync(db, args, ct);
            if (server is null) return (null, null, serverErr);
            serverFilter = server;
        }

        if (!string.IsNullOrWhiteSpace(presetIdRaw) || (Guid.TryParse(presetRaw, out _)))
        {
            var idStr = !string.IsNullOrWhiteSpace(presetIdRaw) ? presetIdRaw : presetRaw;
            if (!Guid.TryParse(idStr, out var pid)) return (null, null, $"Invalid preset id '{idStr}'.");
            var p = await db.ModelPresets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == pid, ct);
            if (p is null) return (null, null, $"Preset '{pid}' not found.");
            var srv = await db.ServerInstances.AsNoTracking().FirstOrDefaultAsync(s => s.Id == p.ServerInstanceId, ct);
            if (serverFilter is not null && p.ServerInstanceId != serverFilter.Id)
                return (null, null, $"Preset '{p.Name}' is on server '{srv?.Name ?? "?"}', not '{serverFilter.Name}'.");
            return (p, srv, null);
        }

        if (string.IsNullOrWhiteSpace(presetRaw))
            return required ? (null, null, "Provide 'preset' (name/alias or id) or 'presetId'.") : (null, null, null);

        var query = db.ModelPresets.AsNoTracking().Include(p => p.ServerInstance).AsQueryable();
        if (serverFilter is not null) query = query.Where(p => p.ServerInstanceId == serverFilter.Id);
        var all = await query.ToListAsync(ct);
        var matches = all.Where(p =>
            string.Equals(p.Name, presetRaw, StringComparison.OrdinalIgnoreCase) ||
            AliasMatches(p.Aliases, presetRaw)).ToList();
        // Exact name wins over alias-only matches.
        var exact = matches.Where(p => string.Equals(p.Name, presetRaw, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) matches = exact;
        if (matches.Count == 0)
        {
            var names = all.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => p.Name).Take(60);
            return (null, null, $"Preset '{presetRaw}' not found{(serverFilter is not null ? $" on server '{serverFilter.Name}'" : "")}. Known presets: {string.Join(", ", names)}.");
        }
        if (matches.Count > 1)
        {
            var list = string.Join("; ", matches.Select(p => $"{p.Name} ({p.Id}) on {p.ServerInstance?.Name ?? "?"}"));
            return (null, null, $"Preset '{presetRaw}' is ambiguous: {list}. Specify server or presetId.");
        }
        var preset = matches[0];
        var srv2 = await db.ServerInstances.AsNoTracking().FirstOrDefaultAsync(s => s.Id == preset.ServerInstanceId, ct);
        return (preset, srv2, null);
    }

    private static bool AliasMatches(string? aliases, string name)
    {
        if (string.IsNullOrWhiteSpace(aliases)) return false;
        foreach (var token in aliases.Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token == "*") continue;
            if (string.Equals(token, name, StringComparison.OrdinalIgnoreCase)) return true;
            if (token.Contains('*'))
            {
                var regex = "^" + System.Text.RegularExpressions.Regex.Escape(token).Replace("\\*", ".*") + "$";
                if (System.Text.RegularExpressions.Regex.IsMatch(name, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return true;
            }
        }
        return false;
    }

    private static string ServerLine(ServerInstance s, string? activePreset) =>
        $"{s.Name} ({s.Id}) — engine={s.Engine}, status={s.Status}, enabled={(s.IsEnabled ? "yes" : "no")}, activePreset={activePreset ?? "(none)"}, port={s.Port?.ToString() ?? "-"}, memoryGroup={s.MemoryGroup ?? "-"}, priority={s.Priority}";

    // ---------- read tool bodies ----------

    private static async Task<AssistantToolResult> ReadOverview(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var servers = await db.ServerInstances.AsNoTracking().ToListAsync(ct);
        var presets = await db.ModelPresets.AsNoTracking().ToListAsync(ct);
        var agents = await db.RemoteAgents.AsNoTracking().Select(a => new { a.Id, a.Name, a.IsEnabled, a.LastSeenAt }).ToListAsync(ct);
        var connections = scope.ServiceProvider.GetService<AgentConnectionManager>();
        var queue = scope.ServiceProvider.GetService<IRequestQueueService>();
        var settings = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<GatewaySettings>>().CurrentValue;
        var presetById = presets.ToDictionary(p => p.Id);
        var sb = new StringBuilder();
        sb.AppendLine($"Servers: {servers.Count} total, {servers.Count(s => s.IsEnabled)} enabled, {servers.Count(s => s.Status == ServerStatus.Running)} running, {servers.Count(s => s.Status == ServerStatus.Error)} error, {servers.Count(s => !s.IsEnabled)} disabled.");
        sb.AppendLine($"Presets: {presets.Count} total, {presets.Count(p => p.IsModelAvailable)} available, {presets.Count(p => !p.IsModelAvailable)} unavailable.");
        if (queue is not null) sb.AppendLine($"Queue pending: {queue.PendingCount}");
        sb.AppendLine($"Gateway settings: RequireApiKey={settings.RequireApiKey}, LogFullPayloads={settings.LogFullPayloads}, MaxQueueSize={settings.MaxQueueSize}, QueueTimeoutSeconds={settings.QueueTimeoutSeconds}, RoutingPort={settings.RoutingPort}, BackendTimeoutSeconds={settings.BackendTimeoutSeconds}.");
        foreach (var s in servers.OrderBy(s => s.Priority).ThenBy(s => s.Name))
        {
            var active = s.ActivePresetId is { } pid && presetById.TryGetValue(pid, out var p) ? p.Name : "(none)";
            sb.AppendLine($"- {ServerLine(s, active)}");
        }
        foreach (var a in agents)
        {
            var online = connections?.IsAgentOnline(a.Id) ?? false;
            sb.AppendLine($"Node: {a.Name} (enabled={a.IsEnabled}, online={online})");
        }
        return new AssistantToolResult(true, Short(sb.ToString(), 4000), "Router overview");
    }

    private static async Task<AssistantToolResult> ListServers(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var query = Str(args, "query", out _);
        var servers = await db.ServerInstances.AsNoTracking().ToListAsync(ct);
        var presets = await db.ModelPresets.AsNoTracking().ToListAsync(ct);
        var pById = presets.ToDictionary(p => p.Id);
        if (!string.IsNullOrWhiteSpace(query))
            servers = servers.Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || s.Engine.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        var sb = new StringBuilder();
        foreach (var s in servers.OrderBy(s => s.Priority).ThenBy(s => s.Name))
        {
            var active = s.ActivePresetId is { } pid && pById.TryGetValue(pid, out var p) ? p.Name : null;
            sb.AppendLine(ServerLine(s, active) + $" — link: /Features/Servers/Detail?id={s.Id}");
        }
        if (servers.Count == 0) sb.AppendLine("No servers matched.");
        return new AssistantToolResult(true, Short(sb.ToString(), 5000), $"{servers.Count} server(s)");
    }

    private static async Task<AssistantToolResult> GetServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return new AssistantToolResult(false, err ?? "Server not found.");
        var presets = await db.ModelPresets.AsNoTracking().Where(p => p.ServerInstanceId == server.Id).ToListAsync(ct);
        var active = presets.FirstOrDefault(p => p.Id == server.ActivePresetId);
        var logs = await db.ServerLogs.AsNoTracking().Where(l => l.ServerInstanceId == server.Id)
            .OrderByDescending(l => l.Timestamp).Take(15).ToListAsync(ct);
        var agent = server.AgentId is { } aid ? await db.RemoteAgents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == aid, ct) : null;
        var connections = scope.ServiceProvider.GetService<AgentConnectionManager>();
        var sm = scope.ServiceProvider.GetRequiredService<IServerManager>();
        var startCmd = await sm.GetStartCommandAsync(server.Id);
        var sb = new StringBuilder();
        sb.AppendLine($"Server: {server.Name} ({server.Id})");
        sb.AppendLine($"engine={server.Engine}, status={server.Status}, healthy={server.IsHealthy}, enabled={server.IsEnabled}, port={server.Port}, memoryGroup={server.MemoryGroup ?? "-"}, priority={server.Priority}, idleUnloadMinutes={server.IdleUnloadMinutes?.ToString() ?? "default"}");
        sb.AppendLine($"activePreset={active?.Name ?? "(none)"}, presets={presets.Count}, restartCount={server.RestartCount}");
        if (!string.IsNullOrWhiteSpace(server.LastErrorMessage)) sb.AppendLine($"lastError={Short(DevelopmentRedactor.Redact(server.LastErrorMessage, 500))}");
        if (agent is not null)
        {
            var state = connections is not null ? AgentUiState.From(agent, connections.IsAgentOnline(agent.Id)) : null;
            sb.AppendLine($"node={agent.Name} ({agent.Id}) state={state?.State.ToString() ?? "unknown"} host={agent.EffectiveHost ?? "-"}");
        }
        else sb.AppendLine("node=main (local)");
        if (!string.IsNullOrWhiteSpace(startCmd)) sb.AppendLine($"startCommand={Short(DevelopmentRedactor.Redact(startCmd, 1200))}");
        sb.AppendLine($"link: /Features/Servers/Detail?id={server.Id}");
        if (logs.Count > 0)
        {
            sb.AppendLine("recentLogs:");
            foreach (var l in logs)
                sb.AppendLine($"- {l.Timestamp:O} [{l.Level}] {Short(DevelopmentRedactor.Redact(l.Message, 300))}");
        }
        return new AssistantToolResult(true, Short(sb.ToString(), 6000), $"Server {server.Name}");
    }

    private static async Task<AssistantToolResult> ListPresets(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var servers = await db.ServerInstances.AsNoTracking().ToListAsync(ct);
        var serverById = servers.ToDictionary(s => s.Id);
        ServerInstance? serverFilter = null;
        if (Str(args, "server", out var hasServer) is { Length: > 0 })
        {
            var (srv, srvErr) = await ResolveServerAsync(db, args, ct);
            if (srv is null) return new AssistantToolResult(false, srvErr ?? "Server not found.");
            serverFilter = srv;
        }
        var query = Str(args, "query", out _);
        var onlyAvail = Bool(args, "only_available") ?? false;
        var presets = await db.ModelPresets.AsNoTracking().ToListAsync(ct);
        var filtered = presets.Where(p =>
            (serverFilter is null || p.ServerInstanceId == serverFilter.Id) &&
            (!onlyAvail || p.IsModelAvailable) &&
            (string.IsNullOrWhiteSpace(query) ||
             p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             (!string.IsNullOrWhiteSpace(p.Aliases) && p.Aliases.Contains(query, StringComparison.OrdinalIgnoreCase)))).ToList();
        var sb = new StringBuilder();
        foreach (var p in filtered.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Take(100))
        {
            var srv = serverById.TryGetValue(p.ServerInstanceId, out var s) ? s.Name : "?";
            var aliases = string.IsNullOrWhiteSpace(p.Aliases) ? "-" : Short(p.Aliases.Replace('\n', ','), 60);
            sb.AppendLine($"{p.Id} | {p.Name} | server={srv} | ctx={p.ContextSize?.ToString() ?? "default"} | avail={(p.IsModelAvailable ? "yes" : "no")} | {p.AdmissionClass} | prio={p.Priority?.ToString() ?? "-"} | aliases={aliases}");
        }
        if (filtered.Count == 0) sb.AppendLine("No presets matched.");
        if (filtered.Count > 100) sb.AppendLine($"…({filtered.Count - 100} more)");
        sb.AppendLine("Tip: use get_preset with a name or id for full config.");
        return new AssistantToolResult(true, Short(sb.ToString(), 6000), $"{filtered.Count} preset(s)");
    }

    private static async Task<AssistantToolResult> GetPreset(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var (p, srv, err) = await ResolvePresetAsync(db, args, ct);
        if (p is null) return new AssistantToolResult(false, err ?? "Preset not found.");
        var fallback = p.FallbackPresetId is { } fid ? await db.ModelPresets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == fid, ct) : null;
        var sb = new StringBuilder();
        sb.AppendLine($"Preset: {p.Name} ({p.Id})");
        sb.AppendLine($"server: {srv?.Name ?? "?"} ({srv?.Id}) status={srv?.Status} enabled={srv?.IsEnabled}");
        sb.AppendLine($"available={p.IsModelAvailable}{(string.IsNullOrWhiteSpace(p.ModelUnavailableReason) ? "" : $" reason={Short(p.ModelUnavailableReason, 300)}")}");
        sb.AppendLine($"modelPath={p.ModelPath}");
        sb.AppendLine($"contextSize={p.ContextSize?.ToString() ?? "default (model/engine default)"}, admissionClass={p.AdmissionClass}, priority={p.Priority?.ToString() ?? "server default"}, memoryEstimateMb={p.MemoryEstimateMb?.ToString() ?? "auto"}, idleUnloadMinutes={p.IdleUnloadMinutes?.ToString() ?? "server default"}, keepLoaded={p.KeepLoaded.ToString().ToLowerInvariant()}");
        sb.AppendLine($"sampling: temperature={p.Temperature?.ToString() ?? "default"}, topP={p.TopP?.ToString() ?? "default"}, topK={p.TopK?.ToString() ?? "default"}, minP={p.MinP?.ToString() ?? "default"}, repeatPenalty={p.RepeatPenalty?.ToString() ?? "default"}");
        sb.AppendLine($"engine: gpuLayers={p.GpuLayers?.ToString() ?? "default"}, cacheTypeK={p.CacheTypeK ?? "default"}, cacheTypeV={p.CacheTypeV ?? "default"}, flashAttention={p.FlashAttention ?? "default"}, nCpuMoe={p.NCpuMoe?.ToString() ?? "-"}, cpuMoe={p.CpuMoe?.ToString() ?? "-"}, specType={p.SpecType ?? "-"}, jinja={p.Jinja?.ToString() ?? "default"}, embeddings={p.Embeddings?.ToString() ?? "default"}, reranking={p.Reranking?.ToString() ?? "default"}");
        sb.AppendLine($"fallbackPreset={(fallback is null ? "(none)" : $"{fallback.Name} ({fallback.Id})")}, aliases={(string.IsNullOrWhiteSpace(p.Aliases) ? "-" : Short(p.Aliases.Replace('\n', ','), 200))}");
        sb.AppendLine($"link: /Features/Presets/Edit?id={p.Id}");
        return new AssistantToolResult(true, Short(sb.ToString(), 6000), $"Preset {p.Name}");
    }

    private static async Task<AssistantToolResult> ListModels(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var query = Str(args, "query", out _);
        var models = await db.LocalModels.AsNoTracking().OrderBy(m => m.Name).ToListAsync(ct);
        if (!string.IsNullOrWhiteSpace(query))
            models = models.Where(m => m.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || m.FilePath.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        var sb = new StringBuilder();
        foreach (var m in models.Take(100))
        {
            var size = m.FileSizeBytes is { } b ? $"{b / (1024.0 * 1024 * 1024):0.##} GiB" : "-";
            sb.AppendLine($"{m.Name} | status={m.Status} | format={m.Format} | size={size} | path={m.FilePath}{(string.IsNullOrWhiteSpace(m.StatusMessage) ? "" : $" | note={Short(m.StatusMessage, 120)}")}");
        }
        if (models.Count == 0) sb.AppendLine("No models matched.");
        if (models.Count > 100) sb.AppendLine($"…({models.Count - 100} more)");
        return new AssistantToolResult(true, Short(sb.ToString(), 6000), $"{models.Count} model(s)");
    }

    private static async Task<AssistantToolResult> ListAgents(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var agents = await db.RemoteAgents.AsNoTracking()
            .Select(a => new { a.Id, a.Name, a.IsEnabled, a.Os, a.Version, a.Hostname, a.HostOverride, a.LastRemoteAddress, a.LastSeenAt, a.HandoffTargetName, a.HandoffStartedAt, a.HandoffCompletedAt })
            .ToListAsync(ct);
        var connections = scope.ServiceProvider.GetService<AgentConnectionManager>();
        var sb = new StringBuilder();
        if (agents.Count == 0) sb.AppendLine("No remote nodes enrolled.");
        foreach (var a in agents.OrderBy(a => a.Name))
        {
            var online = connections?.IsAgentOnline(a.Id) ?? false;
            var state = a.HandoffCompletedAt is not null ? $"standby → {a.HandoffTargetName ?? "another router"}" :
                        a.HandoffStartedAt is not null ? $"moving → {a.HandoffTargetName ?? "another router"}" :
                        online ? "online" : "offline";
            var host = !string.IsNullOrWhiteSpace(a.HostOverride) ? a.HostOverride : a.LastRemoteAddress;
            sb.AppendLine($"{a.Name} ({a.Id}) | state={state} | enabled={(a.IsEnabled ? "yes" : "no")} | os={a.Os ?? "-"} | version={a.Version ?? "-"} | host={host ?? "-"} | lastSeen={a.LastSeenAt?.ToString("O") ?? "-"}");
        }
        sb.AppendLine("link: /Features/Agents/Index");
        return new AssistantToolResult(true, Short(sb.ToString(), 5000), $"{agents.Count} node(s)");
    }

    private static async Task<AssistantToolResult> GetSettings(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var s = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<GatewaySettings>>().CurrentValue;
        var lib = await db.ModelLibrarySettings.AsNoTracking().FirstOrDefaultAsync(ct);
        var sb = new StringBuilder();
        sb.AppendLine($"Gateway: RequireApiKey={s.RequireApiKey}, LogFullPayloads={s.LogFullPayloads}, EnableRequestLogging={s.EnableRequestLogging}, RequestLogRetentionDays={s.RequestLogRetentionDays}");
        sb.AppendLine($"Queue: MaxQueueSize={s.MaxQueueSize}, QueueTimeoutSeconds={s.QueueTimeoutSeconds}, DefaultParallelSlots={s.DefaultParallelSlots}, ContextAwareQueuing={s.ContextAwareQueuing}, ContextUsageQueueThresholdPercent={s.ContextUsageQueueThresholdPercent}");
        sb.AppendLine($"Ports/timeouts: Port={s.Port}, RoutingPort={s.RoutingPort}, BackendTimeoutSeconds={s.BackendTimeoutSeconds}");
        sb.AppendLine($"Telemetry: NodeTelemetryIntervalSeconds={s.NodeTelemetryIntervalSeconds}, NodeTelemetryRetentionDays={s.NodeTelemetryRetentionDays}");
        sb.AppendLine($"Model library root: {lib?.RootFolder ?? "(not set)"}");
        sb.AppendLine("Secrets/tokens are intentionally not returned. Edit: /Features/Settings/Index");
        return new AssistantToolResult(true, Short(sb.ToString(), 3000), "Gateway settings");
    }

    private static async Task<AssistantToolResult> GetRecentErrors(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var limit = Math.Clamp(Int(args, "limit", out _) ?? 10, 1, 30);
        var servers = await db.ServerInstances.AsNoTracking().ToDictionaryAsync(s => s.Id, ct);
        var logs = await db.ServerLogs.AsNoTracking()
            .Where(l => l.Level == "Error" || l.Level == "Warning" || l.Level == "error" || l.Level == "warning")
            .OrderByDescending(l => l.Timestamp).Take(limit).ToListAsync(ct);
        var sb = new StringBuilder();
        sb.AppendLine("Server last-error fields:");
        foreach (var s in servers.Values.Where(s => !string.IsNullOrWhiteSpace(s.LastErrorMessage)).OrderBy(s => s.Name))
            sb.AppendLine($"- {s.Name}: {Short(DevelopmentRedactor.Redact(s.LastErrorMessage, 300))} ({s.LastErrorTime:O})");
        var unavailable = await db.ModelPresets.AsNoTracking().Where(p => !p.IsModelAvailable)
            .Select(p => new { p.Name, p.ModelUnavailableReason }).ToListAsync(ct);
        if (unavailable.Count > 0)
        {
            sb.AppendLine("Unavailable presets:");
            foreach (var p in unavailable)
                sb.AppendLine($"- {p.Name}: {Short(DevelopmentRedactor.Redact(p.ModelUnavailableReason ?? "unavailable", 250))}");
        }
        sb.AppendLine("Recent error/warning logs:");
        if (logs.Count == 0) sb.AppendLine("- (none)");
        foreach (var l in logs)
        {
            var srv = servers.TryGetValue(l.ServerInstanceId, out var s) ? s.Name : "?";
            sb.AppendLine($"- {l.Timestamp:O} [{srv}] {l.Level}: {Short(DevelopmentRedactor.Redact(l.Message, 300))}");
        }
        return new AssistantToolResult(true, Short(sb.ToString(), 6000), "Recent errors");
    }

    private static async Task<AssistantToolResult> GetStats(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var hours = Math.Clamp(Int(args, "hours", out _) ?? 24, 1, 168);
        var cutoff = DateTimeOffset.UtcNow.AddHours(-hours);
        var rows = await db.ApiRequestLogs.AsNoTracking()
            .Where(l => l.Timestamp >= cutoff)
            .Select(l => new { l.StatusCode, l.TotalLatencyMs, l.PromptTokensProcessed, l.GeneratedTokenCount })
            .ToListAsync(ct);
        var sb = new StringBuilder();
        var errors = rows.Count(r => r.StatusCode >= 400);
        var latencies = rows.Where(r => r.TotalLatencyMs.HasValue).Select(r => r.TotalLatencyMs!.Value).OrderBy(x => x).ToList();
        double? median = latencies.Count == 0 ? null : latencies[latencies.Count / 2];
        double? p95 = latencies.Count == 0 ? null : latencies[Math.Min(latencies.Count - 1, (int)(latencies.Count * 0.95))];
        sb.AppendLine($"Window: last {hours}h; requests={rows.Count}, errors(>=400)={errors}.");
        sb.AppendLine($"Prompt tokens={rows.Sum(r => (long)r.PromptTokensProcessed)}, generated tokens={rows.Sum(r => (long)r.GeneratedTokenCount)}.");
        if (latencies.Count > 0)
            sb.AppendLine($"Latency ms: avg={latencies.Average():0.0}, median={median:0.0}, p95={p95:0.0}, max={latencies[^1]:0.0} (n={latencies.Count}).");
        sb.AppendLine("Charts: /Features/Stats/Dashboard; requests: /Features/RequestLog/Index");
        return new AssistantToolResult(true, Short(sb.ToString(), 3000), $"Stats last {hours}h");
    }

    private static Task<AssistantToolResult> GetBenchmarksSummary(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var svc = scope.ServiceProvider.GetService<IBenchmarkRegistryService>();
        if (svc is null) return Task.FromResult(new AssistantToolResult(false, "Benchmark registry service is not available."));
        try
        {
            var overview = svc.GetOverview();
            var sb = new StringBuilder();
            sb.AppendLine($"available={overview.Available}{(string.IsNullOrWhiteSpace(overview.Warning) ? "" : $" warning={Short(overview.Warning, 200)}")} root={overview.RootPath}");
            sb.AppendLine($"profiles={overview.Profiles.Count}, cases={overview.Cases.Count}, runs={overview.Runs.Count}, evaluations={overview.Evaluations.Count}");
            foreach (var c in overview.Cases.Take(20)) sb.AppendLine($"- case {c.Id} ({c.Kind}): {c.Title}");
            foreach (var e in overview.Evaluations.Take(20)) sb.AppendLine($"- evaluation {e.Id}: {e.Title} (subjects={e.SubjectCount}, samples={e.SampleCount}, ratings={e.RatingCount})");
            sb.AppendLine("link: /Features/Benchmarks/Index");
            return Task.FromResult(new AssistantToolResult(true, Short(sb.ToString(), 4000), "Benchmarks summary"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new AssistantToolResult(false, "Could not read benchmark registry: " + Short(ex.Message, 300)));
        }
    }

    private static Task<AssistantToolResult> GetHelp(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        var query = Str(args, "query", out _);
        var pages = AssistantContextBuilder.HelpPages.Where(h =>
            string.IsNullOrWhiteSpace(query) ||
            h.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            h.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            h.Help.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        var sb = new StringBuilder();
        foreach (var h in pages)
            sb.AppendLine($"[{h.Title}]({h.Path}) — {h.Help}");
        if (pages.Count == 0) sb.AppendLine("No help topic matched.");
        return Task.FromResult(new AssistantToolResult(true, Short(sb.ToString(), 5000), "Dashboard help"));
    }

    private static Task<AssistantToolResult> SearchSource(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        var svc = ctx.Services.GetRequiredService<AssistantSourceSearchService>();
        var query = Str(args, "query", out _);
        var pathFilter = Str(args, "path", out _);
        var useRegex = Bool(args, "regex") ?? false;
        var caseSensitive = Bool(args, "case_sensitive") ?? false;
        var max = Int(args, "max_results", out _) ?? 20;
        var outcome = svc.Search(query, pathFilter, useRegex, caseSensitive, max);
        return Task.FromResult(new AssistantToolResult(outcome.Ok, outcome.Content, outcome.Ok ? "Source search" : null));
    }

    private static Task<AssistantToolResult> ReadSourceFile(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        var svc = ctx.Services.GetRequiredService<AssistantSourceSearchService>();
        var path = Str(args, "path", out _);
        var start = Int(args, "start_line", out _) ?? 1;
        var max = Int(args, "max_lines", out _) ?? 80;
        var outcome = svc.ReadFile(path, start, max);
        return Task.FromResult(new AssistantToolResult(outcome.Ok, outcome.Content, outcome.Ok ? "Source file" : null));
    }

    private static Task<AssistantToolResult> FindSourceFiles(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        var svc = ctx.Services.GetRequiredService<AssistantSourceSearchService>();
        var query = Str(args, "query", out _);
        var pathFilter = Str(args, "path", out _);
        var max = Int(args, "max_results", out _) ?? 40;
        var outcome = svc.FindFiles(query, pathFilter, max);
        return Task.FromResult(new AssistantToolResult(outcome.Ok, outcome.Content, outcome.Ok ? "Source files" : null));
    }

    // ---------- write tool prepare/execute ----------

    private static async Task<AssistantToolPreview> PrepareStartServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return new AssistantToolPreview(false, err ?? "Server not found.", "");
        if (!server.IsEnabled) return new AssistantToolPreview(false, $"Server '{server.Name}' is disabled; enable it first.", "");
        if (server.Status is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Reconnecting or ServerStatus.Stopping)
            return new AssistantToolPreview(false, $"Server '{server.Name}' is currently {server.Status}; stop/restart it instead.", "");
        ModelPreset? preset = null;
        var presetRaw = Str(args, "preset", out _);
        if (!string.IsNullOrWhiteSpace(presetRaw))
        {
            var (p, _, pErr) = await ResolvePresetAsync(db, args, ct);
            if (p is null) return new AssistantToolPreview(false, pErr ?? "Preset not found.", "");
            if (p.ServerInstanceId != server.Id) return new AssistantToolPreview(false, $"Preset '{p.Name}' belongs to another server.", "");
            if (!p.IsModelAvailable) return new AssistantToolPreview(false, $"Preset '{p.Name}' is unavailable: {p.ModelUnavailableReason}", "");
            preset = p;
        }
        else if (server.ActivePresetId is not { } apid || await db.ModelPresets.AsNoTracking().FirstOrDefaultAsync(p => p.Id == apid, ct) is null)
            return new AssistantToolPreview(false, $"Server '{server.Name}' has no active preset; provide 'preset'.", "");
        var target = preset?.Name ?? (await db.ModelPresets.AsNoTracking().FirstOrDefaultAsync(p => p.Id == server.ActivePresetId, ct))?.Name ?? "(active preset)";
        return new AssistantToolPreview(true, "", $"Start server {server.Name} with preset {target}",
            $"Server: {server.Name} ({server.Id})\nCurrent status: {server.Status}\nPreset: {target}\nNote: model loading happens asynchronously after the start command; follow progress on the server detail page.",
            "server", server.Name);
    }

    private static async Task<AssistantToolResult> StartServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var sm = scope.ServiceProvider.GetRequiredService<IServerManager>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return new AssistantToolResult(false, err ?? "Server not found.");
        if (!server.IsEnabled) return new AssistantToolResult(false, $"Server '{server.Name}' is disabled; enable it first.", TargetType: "server", TargetName: server.Name);
        var presetRaw = Str(args, "preset", out _);
        if (!string.IsNullOrWhiteSpace(presetRaw))
        {
            var (p, _, pErr) = await ResolvePresetAsync(db, args, ct);
            if (p is null) return new AssistantToolResult(false, pErr ?? "Preset not found.", TargetType: "server", TargetName: server.Name);
            if (p.ServerInstanceId != server.Id) return new AssistantToolResult(false, $"Preset '{p.Name}' belongs to another server.", TargetType: "server", TargetName: server.Name);
            if (!p.IsModelAvailable) return new AssistantToolResult(false, $"Preset '{p.Name}' is unavailable: {p.ModelUnavailableReason}", TargetType: "server", TargetName: server.Name);
            var ok = await sm.StartWithPresetAsync(server.Id, p.Id, ct);
            return new AssistantToolResult(ok, ok ? $"Start initiated for server '{server.Name}' with preset '{p.Name}'. Model loading is asynchronous — check /Features/Servers/Detail?id={server.Id}." : $"Failed to start server '{server.Name}'.", TargetType: "server", TargetName: server.Name);
        }
        var started = await sm.StartAsync(server.Id, ct);
        return new AssistantToolResult(started, started ? $"Start initiated for server '{server.Name}' with its active preset. Check /Features/Servers/Detail?id={server.Id}." : $"Failed to start server '{server.Name}'.", TargetType: "server", TargetName: server.Name);
    }

    private static async Task<AssistantToolPreview> PrepareStopServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return new AssistantToolPreview(false, err ?? "Server not found.", "");
        if (server.Status is ServerStatus.Starting or ServerStatus.Stopping or ServerStatus.Reconnecting)
            return new AssistantToolPreview(false, $"Server '{server.Name}' is busy ({server.Status}); wait until it settles.", "");
        if (server.Status is not (ServerStatus.Running or ServerStatus.Error))
            return new AssistantToolPreview(false, $"Server '{server.Name}' is not running (status={server.Status}).", "");
        return new AssistantToolPreview(true, "", $"Stop server {server.Name}",
            $"Server: {server.Name} ({server.Id})\nCurrent status: {server.Status}\nLink: /Features/Servers/Detail?id={server.Id}",
            "server", server.Name);
    }

    private static async Task<AssistantToolResult> StopServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var sm = scope.ServiceProvider.GetRequiredService<IServerManager>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return new AssistantToolResult(false, err ?? "Server not found.");
        await sm.StopAsync(server.Id, ct);
        return new AssistantToolResult(true, $"Server '{server.Name}' stopped (or stop requested). See /Features/Servers/Detail?id={server.Id}.", TargetType: "server", TargetName: server.Name);
    }

    private static async Task<AssistantToolPreview> PrepareRestartServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        var (preview, _, _, _, _) = await PrepareRestartCore(ctx, args, requirePreset: false, ct);
        return preview;
    }

    private static async Task<AssistantToolPreview> PrepareSwitchActivePreset(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        var (preview, _, _, _, _) = await PrepareRestartCore(ctx, args, requirePreset: true, ct);
        return preview;
    }

    private static async Task<(AssistantToolPreview Preview, Guid ServerId, Guid PresetId, string ServerName, string PresetName)> PrepareRestartCore(
        AssistantToolContext ctx, JsonElement args, bool requirePreset, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return (new AssistantToolPreview(false, err ?? "Server not found.", ""), Guid.Empty, Guid.Empty, "", "");
        if (!server.IsEnabled) return (new AssistantToolPreview(false, $"Server '{server.Name}' is disabled; enable it first.", ""), Guid.Empty, Guid.Empty, "", "");
        if (server.Status is ServerStatus.Starting or ServerStatus.Stopping or ServerStatus.Reconnecting)
            return (new AssistantToolPreview(false, $"Server '{server.Name}' is busy ({server.Status}); wait until it settles.", ""), Guid.Empty, Guid.Empty, "", "");
        var presetRaw = Str(args, "preset", out _);
        ModelPreset? preset = null;
        if (!string.IsNullOrWhiteSpace(presetRaw))
        {
            var (p, _, pErr) = await ResolvePresetAsync(db, args, ct);
            if (p is null) return (new AssistantToolPreview(false, pErr ?? "Preset not found.", ""), Guid.Empty, Guid.Empty, "", "");
            if (p.ServerInstanceId != server.Id) return (new AssistantToolPreview(false, $"Preset '{p.Name}' belongs to another server.", ""), Guid.Empty, Guid.Empty, "", "");
            if (!p.IsModelAvailable) return (new AssistantToolPreview(false, $"Preset '{p.Name}' is unavailable: {p.ModelUnavailableReason}", ""), Guid.Empty, Guid.Empty, "", "");
            preset = p;
        }
        else
        {
            if (requirePreset) return (new AssistantToolPreview(false, "Provide 'preset' (name/alias or id).", ""), Guid.Empty, Guid.Empty, "", "");
            if (server.ActivePresetId is { } apid)
                preset = await db.ModelPresets.AsNoTracking().FirstOrDefaultAsync(p => p.Id == apid, ct);
            if (preset is null)
                return (new AssistantToolPreview(false, $"Server '{server.Name}' has no active preset; provide 'preset'.", ""), Guid.Empty, Guid.Empty, "", "");
            if (!preset.IsModelAvailable)
                return (new AssistantToolPreview(false, $"Preset '{preset.Name}' is unavailable: {preset.ModelUnavailableReason}", ""), Guid.Empty, Guid.Empty, "", "");
        }
        var verb = server.Status == ServerStatus.Running ? "Switch/restart" : server.Status == ServerStatus.Idle ? "Start" : "Restart";
        var summary = server.Status == ServerStatus.Running
            ? $"Switch server {server.Name} to preset {preset.Name} (live swap/restart)"
            : $"{verb} server {server.Name} with preset {preset.Name}";
        var details = $"Server: {server.Name} ({server.Id})\nCurrent status: {server.Status}\nTarget preset: {preset.Name} ({preset.Id})\n" +
                      (server.Status == ServerStatus.Running ? "The running model will be swapped/restarted, interrupting in-flight requests on this server.\n" : "") +
                      $"Link: /Features/Servers/Detail?id={server.Id}";
        return (new AssistantToolPreview(true, "", summary, details, "server", server.Name), server.Id, preset.Id, server.Name, preset.Name);
    }

    private static async Task<AssistantToolResult> RestartServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        var (preview, serverId, presetId, serverName, presetName) = await PrepareRestartCore(ctx, args, requirePreset: false, ct);
        if (!preview.Ok) return new AssistantToolResult(false, preview.Error, TargetType: "server", TargetName: serverName);
        using var scope = ctx.Services.CreateScope();
        var sm = scope.ServiceProvider.GetRequiredService<IServerManager>();
        var ok = await sm.RestartWithPresetAsync(serverId, presetId, ct);
        return new AssistantToolResult(ok,
            ok ? $"{preview.Summary}: initiated. Model loading/swapping is asynchronous — check /Features/Servers/Detail?id={serverId}." : $"Failed to restart server '{serverName}'.",
            TargetType: "server", TargetName: serverName);
    }

    private static async Task<AssistantToolResult> SwitchActivePreset(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        var (preview, serverId, presetId, serverName, _) = await PrepareRestartCore(ctx, args, requirePreset: true, ct);
        if (!preview.Ok) return new AssistantToolResult(false, preview.Error, TargetType: "server", TargetName: serverName);
        using var scope = ctx.Services.CreateScope();
        var sm = scope.ServiceProvider.GetRequiredService<IServerManager>();
        var ok = await sm.RestartWithPresetAsync(serverId, presetId, ct);
        return new AssistantToolResult(ok,
            ok ? $"{preview.Summary}: initiated. Check /Features/Servers/Detail?id={serverId}." : $"Failed to switch preset on server '{serverName}'.",
            TargetType: "server", TargetName: serverName);
    }

    private static async Task<AssistantToolPreview> PrepareEnableServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return new AssistantToolPreview(false, err ?? "Server not found.", "");
        if (server.IsEnabled) return new AssistantToolPreview(false, $"Server '{server.Name}' is already enabled.", "");
        return new AssistantToolPreview(true, "", $"Enable server {server.Name}",
            $"Server: {server.Name} ({server.Id})\nDisabled reason: {server.DisabledReason ?? "(none)"}\nLink: /Features/Servers/Detail?id={server.Id}", "server", server.Name);
    }

    private static async Task<AssistantToolResult> EnableServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var lifecycle = scope.ServiceProvider.GetRequiredService<ServerLifecycleService>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return new AssistantToolResult(false, err ?? "Server not found.");
        await lifecycle.SetEnabledAsync(server.Id, enabled: true, stop: false, reason: null, ct);
        return new AssistantToolResult(true, $"Server '{server.Name}' enabled for inference.", TargetType: "server", TargetName: server.Name);
    }

    private static async Task<AssistantToolPreview> PrepareDisableServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return new AssistantToolPreview(false, err ?? "Server not found.", "");
        if (!server.IsEnabled) return new AssistantToolPreview(false, $"Server '{server.Name}' is already disabled.", "");
        var stop = Bool(args, "stop") ?? false;
        var reason = Str(args, "reason", out _);
        return new AssistantToolPreview(true, "", $"Disable server {server.Name}" + (stop ? " (stop after drain)" : " (keep running until stopped)"),
            $"Server: {server.Name} ({server.Id})\nCurrent status: {server.Status}\nStop after in-flight work drains: {(stop ? "yes" : "no")}\nReason: {(string.IsNullOrWhiteSpace(reason) ? "(none)" : Short(DevelopmentRedactor.Redact(reason, 200)))}\nLink: /Features/Servers/Detail?id={server.Id}",
            "server", server.Name);
    }

    private static async Task<AssistantToolResult> DisableServer(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var lifecycle = scope.ServiceProvider.GetRequiredService<ServerLifecycleService>();
        var (server, err) = await ResolveServerAsync(db, args, ct);
        if (server is null) return new AssistantToolResult(false, err ?? "Server not found.");
        var stop = Bool(args, "stop") ?? false;
        var reason = Str(args, "reason", out _);
        await lifecycle.SetEnabledAsync(server.Id, enabled: false, stop: stop, reason: reason, ct);
        return new AssistantToolResult(true,
            stop ? $"Server '{server.Name}' disabled; it will stop after in-flight work drains (or timeout)." : $"Server '{server.Name}' disabled for new inference (still running).",
            TargetType: "server", TargetName: server.Name);
    }

    private static readonly string[] AllowedPresetFields =
    [
        "contextSize", "temperature", "topP", "topK", "minP", "repeatPenalty",
        "priority", "memoryEstimateMb", "idleUnloadMinutes", "keepLoaded", "admissionClass",
    ];

    private sealed record PresetFieldPlan(Dictionary<string, object?> Values, List<string> Descriptions);

    private static async Task<(ModelPreset? Preset, ServerInstance? Server, PresetFieldPlan? Plan, string? Error)> BuildPresetFieldPlanAsync(
        IServiceProvider services, JsonElement args, CancellationToken ct)
    {
        var db = services.GetRequiredService<LRDbContext>();
        var (preset, server, err) = await ResolvePresetAsync(db, args, ct, required: true);
        if (preset is null) return (null, null, null, err ?? "Preset not found.");
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
            return (null, server, null, "Provide a 'fields' object.");
        var values = new Dictionary<string, object?>();
        var descriptions = new List<string>();
        foreach (var prop in fields.EnumerateObject())
        {
            if (!AllowedPresetFields.Contains(prop.Name, StringComparer.OrdinalIgnoreCase))
                return (null, server, null, $"Field '{prop.Name}' is not allowlisted. Allowed: {string.Join(", ", AllowedPresetFields)}.");
            var v = prop.Value;
            switch (prop.Name.ToLowerInvariant())
            {
                case "contextsize":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var ctxSize) || ctxSize < 256 || ctxSize > 2097152)
                        return (null, server, null, "contextSize must be an integer between 256 and 2097152.");
                    values["ContextSize"] = ctxSize; descriptions.Add($"contextSize: {preset.ContextSize?.ToString() ?? "default"} → {ctxSize}"); break;
                case "temperature":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var temp) || temp < 0 || temp > 5)
                        return (null, server, null, "temperature must be 0..5.");
                    values["Temperature"] = (float)temp; descriptions.Add($"temperature: {preset.Temperature?.ToString() ?? "default"} → {temp}"); break;
                case "topp":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var topP) || topP < 0 || topP > 1)
                        return (null, server, null, "topP must be 0..1.");
                    values["TopP"] = (float)topP; descriptions.Add($"topP: {preset.TopP?.ToString() ?? "default"} → {topP}"); break;
                case "topk":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var topK) || topK < 0 || topK > 1000)
                        return (null, server, null, "topK must be 0..1000.");
                    values["TopK"] = topK; descriptions.Add($"topK: {preset.TopK?.ToString() ?? "default"} → {topK}"); break;
                case "minp":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var minP) || minP < 0 || minP > 1)
                        return (null, server, null, "minP must be 0..1.");
                    values["MinP"] = (float)minP; descriptions.Add($"minP: {preset.MinP?.ToString() ?? "default"} → {minP}"); break;
                case "repeatpenalty":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var rp) || rp < 0 || rp > 5)
                        return (null, server, null, "repeatPenalty must be 0..5.");
                    values["RepeatPenalty"] = (float)rp; descriptions.Add($"repeatPenalty: {preset.RepeatPenalty?.ToString() ?? "default"} → {rp}"); break;
                case "priority":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var prio) || prio < -1000 || prio > 1000)
                        return (null, server, null, "priority must be -1000..1000.");
                    values["Priority"] = prio; descriptions.Add($"priority: {preset.Priority?.ToString() ?? "server default"} → {prio}"); break;
                case "memoryestimatemib":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var mem) || mem < 0 || mem > 200000)
                        return (null, server, null, "memoryEstimateMb must be 0..200000.");
                    values["MemoryEstimateMb"] = mem; descriptions.Add($"memoryEstimateMb: {preset.MemoryEstimateMb?.ToString() ?? "auto"} → {mem}"); break;
                case "idleunloadminutes":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var idle) || idle < 0 || idle > 10080)
                        return (null, server, null, "idleUnloadMinutes must be 0..10080 (0 = never).");
                    values["IdleUnloadMinutes"] = idle; descriptions.Add($"idleUnloadMinutes: {preset.IdleUnloadMinutes?.ToString() ?? "server default"} → {idle}"); break;
                case "keeploaded":
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return (null, server, null, "keepLoaded must be boolean.");
                    var keep = v.GetBoolean();
                    values["KeepLoaded"] = keep; descriptions.Add($"keepLoaded: {preset.KeepLoaded.ToString().ToLowerInvariant()} → {keep.ToString().ToLowerInvariant()}"); break;
                case "admissionclass":
                    if (v.ValueKind != JsonValueKind.String || !Enum.TryParse<ModelAdmissionClass>(v.GetString(), true, out var admission))
                        return (null, server, null, "admissionClass must be Resident, Offload or Batch.");
                    values["AdmissionClass"] = admission; descriptions.Add($"admissionClass: {preset.AdmissionClass} → {admission}"); break;
                default:
                    return (null, server, null, $"Field '{prop.Name}' is not supported.");
            }
        }
        if (values.Count == 0) return (null, server, null, "Provide at least one field to update.");
        return (preset, server, new PresetFieldPlan(values, descriptions), null);
    }

    private static async Task<AssistantToolPreview> PrepareUpdatePresetFields(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var (preset, server, plan, err) = await BuildPresetFieldPlanAsync(scope.ServiceProvider, args, ct);
        if (preset is null || plan is null) return new AssistantToolPreview(false, err ?? "Invalid preset update.", "");
        var running = server is not null && server.Status == ServerStatus.Running && server.ActivePresetId == preset.Id;
        var details = $"Preset: {preset.Name} ({preset.Id}) on {server?.Name ?? "?"}\nChanges:\n - " + string.Join("\n - ", plan.Descriptions) +
                      (running ? "\nNote: the server is currently running this preset; the change takes effect after a restart/swap." : "\nNote: applies on next start/swap.") +
                      $"\nLink: /Features/Presets/Edit?id={preset.Id}";
        return new AssistantToolPreview(true, "", $"Update preset {preset.Name}: {string.Join("; ", plan.Descriptions)}", details, "preset", preset.Name);
    }

    private static async Task<AssistantToolResult> UpdatePresetFields(AssistantToolContext ctx, JsonElement args, CancellationToken ct)
    {
        using var scope = ctx.Services.CreateScope();
        var (preset, server, plan, err) = await BuildPresetFieldPlanAsync(scope.ServiceProvider, args, ct);
        if (preset is null || plan is null) return new AssistantToolResult(false, err ?? "Invalid preset update.", TargetType: "preset", TargetName: preset?.Name);
        var pm = scope.ServiceProvider.GetRequiredService<IPresetManager>();
        var current = await pm.GetByIdAsync(preset.Id);
        if (current is null) return new AssistantToolResult(false, "Preset no longer exists.", TargetType: "preset", TargetName: preset.Name);
        foreach (var (key, value) in plan.Values)
        {
            var prop = typeof(ModelPreset).GetProperty(key);
            if (prop is null) continue;
            prop.SetValue(current, value, null);
        }
        await pm.UpdateAsync(current.Id, current);
        return new AssistantToolResult(true,
            $"Updated preset '{current.Name}': {string.Join("; ", plan.Descriptions)}. Takes effect on next start/restart (restart the server if it is running this preset).",
            TargetType: "preset", TargetName: current.Name);
    }
}
