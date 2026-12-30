using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

using LR.Application.Pages.Api;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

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
        var enabled = servers.Where(s => s.IsEnabled).ToList();
        var byServer = enabled.ToDictionary(s => s.Id);
        var all = _presetManager.GetAllPresets().Where(p => p.IsModelAvailable).ToList();
        Presets = all
            .Where(p =>
            {
                if (!byServer.TryGetValue(p.ServerInstanceId, out var server)) return false;
                var modality = _engines.ModalityOf(server.Engine);
                return modality switch
                {
                    EngineModality.Audio or EngineModality.Image => true,
                    _ => !ModelKindClassifier.IsDecisionOnly(p.GgufDecisionType),
                };
            })
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Page();
    }
}
