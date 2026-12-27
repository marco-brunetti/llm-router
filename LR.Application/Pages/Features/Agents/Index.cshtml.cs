using System.Text.Json;

using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

using LR.Application.Agents;
using LR.Core.Agents;
using LR.Core.Data;
using LR.Core.Models;

namespace LR.Application.Pages.Features.Agents;

public class AgentsIndexModel : PageModel
{
    private readonly LRDbContext _context;
    private readonly AgentConnectionManager _connections;
    private readonly AgentSettingsService _settings;
    private readonly AgentPackageCatalog _packages;

    public AgentsIndexModel(LRDbContext context, AgentConnectionManager connections, AgentSettingsService settings, AgentPackageCatalog packages)
    {
        _context = context;
        _connections = connections;
        _settings = settings;
        _packages = packages;
    }

    public List<AgentRow> Agents { get; private set; } = new();
    public List<PendingClaimRow> PendingClaims { get; private set; } = new();
    public List<PendingTakeoverRow> PendingTakeovers { get; private set; } = new();
    public string RouterUrl { get; private set; } = string.Empty;
    public string RouterName { get; private set; } = string.Empty;
    public string? PublicUrl { get; private set; }
    public string EnrollmentToken { get; private set; } = string.Empty;
    public string? PackageVersion { get; private set; }
    public IReadOnlyList<(string Rid, AgentPackageEntry? Entry)> Packages { get; private set; } = [];
    public string PackageFolder => _packages.Folder;

    /// <summary>The router URL points at this machine only — agents elsewhere couldn't reach it.</summary>
    public bool RouterUrlIsLoopback =>
        Uri.TryCreate(RouterUrl, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    public string LinuxCommand => AgentInstallScripts.LinuxCommand(RouterUrl, EnrollmentToken);
    public string WindowsCommand => AgentInstallScripts.WindowsCommand(RouterUrl, EnrollmentToken);

    public async Task OnGetAsync()
    {
        var settings = await _settings.GetAsync();
        PublicUrl = settings.PublicUrl;
        RouterUrl = AgentSettingsService.ResolveRouterUrl(settings, Request);
        RouterName = AgentSettingsService.ResolveRouterName(settings);
        EnrollmentToken = settings.EnrollmentToken;
        PackageVersion = _packages.LatestVersion;
        Packages = _packages.Availability();

        var agents = await _context.RemoteAgents.AsNoTracking().OrderBy(a => a.Name).ToListAsync();
        var now = DateTime.UtcNow;
        var pending = await _context.PendingAgentClaims
            .Where(c => c.Status == PendingAgentClaimStatus.Pending)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();
        var expired = pending.Where(c => c.ExpiresAt <= now).ToList();
        if (expired.Count > 0)
        {
            foreach (var c in expired) c.Status = PendingAgentClaimStatus.Expired;
            await _context.SaveChangesAsync();
            pending = pending.Where(c => c.ExpiresAt > now).ToList();
        }
        var agentNames = agents.ToDictionary(a => a.Id, a => a.Name);
        var takeovers = await _context.PendingAgentTakeovers
            .Where(t => t.Status == PendingAgentTakeoverStatus.Pending)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync();
        var expiredTakeovers = takeovers.Where(t => t.ExpiresAt <= now).ToList();
        if (expiredTakeovers.Count > 0)
        {
            foreach (var t in expiredTakeovers) { t.Status = PendingAgentTakeoverStatus.Expired; t.DecidedAt = now; }
            await _context.SaveChangesAsync();
            takeovers = takeovers.Where(t => t.ExpiresAt > now).ToList();
        }
        PendingTakeovers = takeovers.Select(t => new PendingTakeoverRow(
            t,
            agentNames.TryGetValue(t.AgentId, out var name) ? name : "node")).ToList();
        PendingClaims = pending.Select(c =>
        {
            AgentWorkloadSummary? workload = null;
            if (!string.IsNullOrWhiteSpace(c.WorkloadJson))
            {
                try { workload = JsonSerializer.Deserialize<AgentWorkloadSummary>(c.WorkloadJson, AgentProtocol.JsonOptions); }
                catch (JsonException) { }
            }
            var nodeName = c.PreferredAgentId is { } id && agentNames.TryGetValue(id, out var name)
                ? name : c.Hostname ?? "Node";
            return new PendingClaimRow(c, nodeName, workload);
        }).ToList();

        var serverCounts = await _context.ServerInstances.Where(s => s.AgentId != null)
            .GroupBy(s => s.AgentId!.Value)
            .Select(g => new { g.Key, Total = g.Count(), Running = g.Count(s => s.Status == ServerStatus.Running) })
            .ToDictionaryAsync(x => x.Key);
        var buildCounts = await _context.EngineBuilds.Where(b => b.AgentId != null)
            .GroupBy(b => b.AgentId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
        var modelCounts = await _context.LocalModels.Where(m => m.AgentId != null)
            .GroupBy(m => m.AgentId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);

        Agents = agents.Select(a =>
        {
            var live = _connections.GetConnection(a.Id);
            var info = live?.SystemInfo ?? ParseInfo(a.SystemInfoJson);
            var state = AgentUiState.From(a, _connections.IsAgentOnline(a.Id));
            serverCounts.TryGetValue(a.Id, out var servers);
            return new AgentRow(
                a,
                state,
                live?.Hello?.Version ?? a.Version,
                info,
                servers?.Total ?? 0,
                servers?.Running ?? 0,
                buildCounts.GetValueOrDefault(a.Id),
                modelCounts.GetValueOrDefault(a.Id),
                PackageVersion is not null && (live?.Hello?.Version ?? a.Version) is { } v && !v.Equals(PackageVersion, StringComparison.OrdinalIgnoreCase));
        }).ToList();
    }

    public static AgentSystemInfo? ParseInfo(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<AgentSystemInfo>(json, AgentProtocol.JsonOptions); }
        catch { return null; }
    }

    public static string FormatBytes(long? bytes)
    {
        if (bytes is not { } b) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = b;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
}

public sealed record AgentRow(
    RemoteAgent Agent,
    AgentUiState State,
    string? Version,
    AgentSystemInfo? Info,
    int Servers,
    int RunningServers,
    int Engines,
    int Models,
    bool Outdated)
{
    public bool Online => State.Available;
}

public sealed record PendingClaimRow(PendingAgentClaim Claim, string NodeName, AgentWorkloadSummary? Workload);
public sealed record PendingTakeoverRow(PendingAgentTakeover Request, string NodeName);
