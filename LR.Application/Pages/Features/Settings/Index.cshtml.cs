using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

using LR.Application.Services.Assistant;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Application.Pages.Features.Settings;

public class IndexModel : PageModel
{
    public string StatusMessage { get; set; } = string.Empty;
    public bool CleanupRan { get; set; }
    public long DeletedCount { get; set; }

    private readonly IOptionsSnapshot<GatewaySettings> _settings;
    private readonly IOptionsSnapshot<AssistantOptions> _assistantSettings;
    private readonly IApiRequestLogger _requestLogger;
    private readonly IModelLibrarySettingsService _modelLibrarySettings;

    // Bound form fields
    [BindProperty]
    public bool EnableRequestLogging { get; set; }

    [BindProperty]
    public bool LogFullPayloads { get; set; }

    [BindProperty]
    public int RequestLogRetentionDays { get; set; } = 7;

    [BindProperty]
    public int MaxQueueSize { get; set; } = 100;

    [BindProperty]
    public int QueueTimeoutSeconds { get; set; } = 300;

    [BindProperty]
    public int DefaultParallelSlots { get; set; } = 4;

    [BindProperty]
    public bool ContextAwareQueuing { get; set; }

    [BindProperty]
    public int ContextUsageQueueThresholdPercent { get; set; } = 90;

    [BindProperty]
    public bool RequireApiKey { get; set; }

    [BindProperty]
    public int RoutingPort { get; set; }

    [BindProperty]
    public string ModelRootFolder { get; set; } = string.Empty;

    [BindProperty]
    public string SourceRoots { get; set; } = string.Empty;

    public int MaxSourceRootsLength => AssistantSourceRootsSetting.MaxLength;

    public int AdminPort { get; set; }

    // Path to appsettings.json for persisting changes
    private static string ConfigPath =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");

    public IndexModel(
        IOptionsSnapshot<GatewaySettings> settings,
        IOptionsSnapshot<AssistantOptions> assistantSettings,
        IApiRequestLogger requestLogger,
        IModelLibrarySettingsService modelLibrarySettings)
    {
        _settings = settings;
        _assistantSettings = assistantSettings;
        _requestLogger = requestLogger;
        _modelLibrarySettings = modelLibrarySettings;
    }

    public async Task OnGetAsync()
    {
        ModelRootFolder = (await _modelLibrarySettings.GetAsync()).RootFolder;
        LoadGatewayValues();
        LoadAssistantValues();
    }

    private void LoadAssistantValues()
    {
        SourceRoots = _assistantSettings.Value.SourceRoots ?? string.Empty;
    }

    private void LoadGatewayValues()
    {
        var s = _settings.Value;
        EnableRequestLogging = s.EnableRequestLogging;
        LogFullPayloads = s.LogFullPayloads;
        RequestLogRetentionDays = s.RequestLogRetentionDays;
        MaxQueueSize = s.MaxQueueSize;
        QueueTimeoutSeconds = s.QueueTimeoutSeconds;
        DefaultParallelSlots = s.DefaultParallelSlots;
        ContextAwareQueuing = s.ContextAwareQueuing;
        ContextUsageQueueThresholdPercent = s.ContextUsageQueueThresholdPercent;
        RequireApiKey = s.RequireApiKey;
        RoutingPort = s.RoutingPort;
        AdminPort = s.Port;
    }

    public async Task<IActionResult> OnPostAsync([FromForm] string? action)
    {
        string? savedSourceRoots = null;

        if (action == "cleanup")
        {
            try
            {
                var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, RequestLogRetentionDays));
                DeletedCount = await _requestLogger.DeleteOlderThanAsync(cutoff);
                CleanupRan = true;
                StatusMessage = $"Deleted {DeletedCount} old log entries.";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Cleanup failed: {ex.Message}";
            }
        }
        else if (action == "save")
        {
            try
            {
                if (!AssistantSourceRootsSetting.TryNormalize(SourceRoots, out var normalizedSourceRoots, out var sourceRootsError))
                    throw new InvalidOperationException(sourceRootsError);

                // Read current config, update the Gateway and Assistant sections, write back
                var json = System.IO.File.ReadAllText(ConfigPath);
                using var doc = JsonDocument.Parse(json);
                using var stream = new MemoryStream();
                using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

                // Deep clone with modifications — for simplicity we re-serialize the whole file
                var raw = System.Text.Json.JsonSerializer.Serialize(doc.RootElement);
                var config = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(raw);

                if (config != null && config.TryGetValue("Gateway", out var gatewayObj))
                {
                    // Update settings in memory — the IOptionsSnapshot will pick up on next request from file
                    var gwRaw = System.Text.Json.JsonSerializer.Serialize(gatewayObj);
                    var gatewayDict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(gwRaw);

                    if (gatewayDict != null)
                    {
                        gatewayDict["EnableRequestLogging"] = EnableRequestLogging;
                        gatewayDict["LogFullPayloads"] = LogFullPayloads;
                        gatewayDict["RequestLogRetentionDays"] = RequestLogRetentionDays;
                        gatewayDict["MaxQueueSize"] = MaxQueueSize;
                        gatewayDict["QueueTimeoutSeconds"] = QueueTimeoutSeconds;
                        gatewayDict["DefaultParallelSlots"] = DefaultParallelSlots;
                        gatewayDict["ContextAwareQueuing"] = ContextAwareQueuing;
                        gatewayDict["ContextUsageQueueThresholdPercent"] = ContextUsageQueueThresholdPercent;
                        gatewayDict["RequireApiKey"] = RequireApiKey;
                        gatewayDict["RoutingPort"] = RoutingPort;
                        config["Gateway"] = gatewayDict;
                    }
                }

                if (config != null)
                {
                    Dictionary<string, object>? assistantDict = null;
                    if (config.TryGetValue("Assistant", out var assistantObj))
                    {
                        try
                        {
                            var assistantRaw = System.Text.Json.JsonSerializer.Serialize(assistantObj);
                            assistantDict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(assistantRaw);
                        }
                        catch
                        {
                            assistantDict = null;
                        }
                    }
                    assistantDict ??= new Dictionary<string, object>();
                    assistantDict["SourceRoots"] = normalizedSourceRoots;
                    config["Assistant"] = assistantDict;
                }

                var updatedJson = System.Text.Json.JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
                System.IO.File.WriteAllText(ConfigPath, updatedJson);

                var savedToken = (await _modelLibrarySettings.GetAsync()).HuggingFaceApiToken;
                await _modelLibrarySettings.SaveAsync(ModelRootFolder ?? string.Empty, savedToken);
                savedSourceRoots = normalizedSourceRoots;
                StatusMessage = "Settings saved successfully.";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Failed to save settings: {ex.Message}";
            }
        }

        // Re-read values for display
        LoadGatewayValues();
        if (savedSourceRoots is not null)
            SourceRoots = savedSourceRoots;
        else
            LoadAssistantValues();

        if (action == "save" && !StatusMessage.Contains("failed", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage += " Port changes take effect after restarting the router.";
        }

        return Page();
    }
}
