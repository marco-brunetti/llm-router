using Microsoft.EntityFrameworkCore;

using LR.Application.Agents;
using LR.Core.Data;
using LR.Core.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace LR.Application.Pages.Features.Presets;

public class PresetsListModel : PageModel
{
    private readonly LRDbContext _context;
    private readonly IPresetManager _presetManager;
    private readonly IServerManager _serverManager;
    private readonly IModelLibrary _modelLibrary;
    private readonly AgentConnectionManager _connections;

    public IReadOnlyList<Core.Models.ModelPreset> Presets { get; set; } = new List<Core.Models.ModelPreset>();
    public IReadOnlyList<Core.Models.ServerInstance> Servers { get; set; } = new List<Core.Models.ServerInstance>();
    public Dictionary<Guid, Core.Models.LocalModel> ModelsById { get; set; } = new();
    public Dictionary<Guid, AgentUiState> AgentStates { get; set; } = new();

    public PresetsListModel(LRDbContext context, IPresetManager presetManager, IServerManager serverManager,
        IModelLibrary modelLibrary, AgentConnectionManager connections)
    {
        _context = context;
        _presetManager = presetManager;
        _serverManager = serverManager;
        _modelLibrary = modelLibrary;
        _connections = connections;
    }

    public bool IsNodeAvailable(Core.Models.ServerInstance? server) =>
        server?.AgentId is not { } id || (AgentStates.TryGetValue(id, out var st) && st.Available);

    public AgentUiState? NodeState(Core.Models.ServerInstance? server) =>
        server?.AgentId is { } id && AgentStates.TryGetValue(id, out var st) ? st : null;

    public async Task OnGetAsync([FromQuery] Guid? serverId = null)
    {
        if (serverId.HasValue && serverId.Value != Guid.Empty)
            Presets = await _presetManager.GetByServerInstanceIdAsync(serverId.Value);
        else
            // No filter — get all presets from DB directly
            Presets = (await _context.ModelPresets.ToListAsync()).AsReadOnly();

        Servers = _serverManager.GetAllInstances();
        ModelsById = (await _modelLibrary.GetAllAsync()).ToDictionary(m => m.Id);
        var agents = await _context.RemoteAgents.AsNoTracking().ToListAsync();
        AgentStates = agents.ToDictionary(a => a.Id, a => AgentUiState.From(a, _connections.IsAgentOnline(a.Id)));
    }

    public async Task<IActionResult> OnPostDeleteAsync([FromQuery] Guid id)
    {
        var ok = await _presetManager.DeleteAsync(id);
        if (!ok)
            return BadRequest("Preset not found.");
        return new OkResult();
    }
}

