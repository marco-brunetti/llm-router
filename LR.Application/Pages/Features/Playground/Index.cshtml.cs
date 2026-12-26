using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

using LR.Application.Pages.Api;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Application.Pages.Features.Playground;

public class IndexModel : PageModel
{
    private readonly IPresetManager _presetManager;
    private readonly IServerManager _serverManager;
    private readonly IEngineCatalog _engines;

    public IndexModel(IPresetManager presetManager, IServerManager serverManager, IEngineCatalog engines)
    {
        _presetManager = presetManager;
        _serverManager = serverManager;
        _engines = engines;
    }

    public IReadOnlyList<ModelPreset> Presets { get; set; } = new List<ModelPreset>();

    /// <summary>Preset to preselect, e.g. when arriving from a preset's page.</summary>
    [BindProperty(SupportsGet = true)]
    public Guid? PresetId { get; set; }

    /// <summary>Presets whose model is running right now; the picker defaults to one of these so a send doesn't swap models unnoticed.</summary>
    public IReadOnlySet<Guid> LoadedPresetIds { get; set; } = new HashSet<Guid>();

    public IActionResult OnGet()
    {
        var servers = _serverManager.GetAllInstances();
        LoadedPresetIds = servers.Where(s => s.Status == ServerStatus.Running && s.ActivePresetId is not null).Select(s => s.ActivePresetId!.Value).ToHashSet();
        var all = _presetManager.GetAllPresets().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        Presets = all.ForChat(servers, _engines).ToList();
        return Page();
    }
}
