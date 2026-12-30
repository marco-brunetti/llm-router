using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

using LR.Application.Agents;
using LR.Core.Agents;
using LR.Core.Data;
using LR.Core.Models;

namespace LR.Application.Pages.Features.Agents;

public class AgentDetailModel : PageModel
{
    private readonly LRDbContext _context;
    private readonly AgentConnectionManager _connections;
    private readonly AgentDeploymentService _deployment;
    private readonly AgentPackageCatalog _packages;
    private readonly AgentSettingsService _settings;

    public AgentDetailModel(LRDbContext context, AgentConnectionManager connections, AgentDeploymentService deployment,
        AgentPackageCatalog packages, AgentSettingsService settings)
    {
        _context = context;
        _connections = connections;
        _deployment = deployment;
        _packages = packages;
        _settings = settings;
    }

    public RemoteAgent Agent { get; private set; } = null!;
    public AgentConnection? Live { get; private set; }
    public AgentSystemInfo? Info { get; private set; }
    public List<ServerInstance> Servers { get; private set; } = new();
    public List<LocalModel> Models { get; private set; } = new();
    public List<LocalModel> RouterLibrary { get; private set; } = new();
    public IReadOnlyList<AgentActivity> Activity { get; private set; } = [];
    public string? PackageVersion { get; private set; }
    public bool HasPackageForAgent { get; private set; }
    public AgentUiState State { get; private set; } = new(AgentAvailability.Offline, null, null, null, null, null);
    public PendingClaimRow? PendingClaim { get; private set; }
    public string RouterName { get; private set; } = string.Empty;
    public string RouterUrl { get; private set; } = string.Empty;
    public string LinuxReconnectCommand { get; private set; } = string.Empty;
    public string WindowsReconnectCommand { get; private set; } = string.Empty;

    public bool Online => State.Available;
    public bool CanMove => Online && Live?.Hello?.SupportsHandoff == true;
    public string EngineRoot => AgentDeploymentService.EngineRootOf(Agent);
    public string ModelRoot => AgentDeploymentService.ModelRootOf(Agent);
    public AgentJobProgress? ProgressOf(Guid id) => _deployment.GetProgress(id);

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        var agent = await _context.RemoteAgents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id);
        if (agent is null) return NotFound();
        Agent = agent;
        Live = _connections.GetConnection(id);
        State = AgentUiState.From(agent, _connections.IsAgentOnline(id));
        Info = Live?.SystemInfo ?? AgentsIndexModel.ParseInfo(agent.SystemInfoJson);
        Activity = _connections.GetActivity(id);
        PackageVersion = _packages.LatestVersion;
        HasPackageForAgent = _packages.Find(Live?.Hello?.Rid ?? agent.Rid) is not null;

        var settings = await _settings.GetAsync();
        RouterName = AgentSettingsService.ResolveRouterName(settings);
        RouterUrl = AgentSettingsService.ResolveRouterUrl(settings, Request);
        LinuxReconnectCommand = AgentInstallScripts.LinuxCommand(RouterUrl, settings.EnrollmentToken, agent.Id);
        WindowsReconnectCommand = AgentInstallScripts.WindowsCommand(RouterUrl, settings.EnrollmentToken, agent.Id);
        var pending = await _context.PendingAgentClaims.AsNoTracking()
            .Where(c => c.PreferredAgentId == id && c.Status == PendingAgentClaimStatus.Pending)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync();
        if (pending is not null && pending.ExpiresAt > DateTime.UtcNow)
        {
            AgentWorkloadSummary? workload = null;
            if (!string.IsNullOrWhiteSpace(pending.WorkloadJson))
            {
                try { workload = System.Text.Json.JsonSerializer.Deserialize<AgentWorkloadSummary>(pending.WorkloadJson, AgentProtocol.JsonOptions); }
                catch (System.Text.Json.JsonException) { }
            }
            PendingClaim = new PendingClaimRow(pending, agent.Name, workload);
        }

        Servers = await _context.ServerInstances.AsNoTracking().Where(s => s.AgentId == id).OrderBy(s => s.Name).ToListAsync();
        Models = (await _context.LocalModels.AsNoTracking().Where(m => m.AgentId == id).ToListAsync()).OrderBy(m => m.Name).ToList();
        RouterLibrary = (await _context.LocalModels.AsNoTracking().Where(m => m.AgentId == null && m.Status == ModelStatus.Ready).ToListAsync())
            .OrderBy(m => m.Name).ToList();
        return Page();
    }

    public static string EngineName(ServerEngine engine) => engine switch
    {
        ServerEngine.LlamaCpp => "llama.cpp",
        ServerEngine.StableDiffusionCpp => "stable-diffusion.cpp",
        ServerEngine.Vllm => "vLLM",
        ServerEngine.TensorFold => "TensorFold",
        ServerEngine.Basalt => "Basalt",
        ServerEngine.AudioCpp => "audio.cpp",
        _ => engine.ToString(),
    };
}
