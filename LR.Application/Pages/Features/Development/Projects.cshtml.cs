using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Mvc;

using LR.Application.Agents;
using LR.Application.Services;
using LR.Core.Services.Development;

namespace LR.Application.Pages.Features.Development;

public sealed class ProjectsModel : DevelopmentPageModel
{
    private readonly DevelopmentService _service;
    private readonly AgentConnectionManager _connections;
    private readonly DevelopmentPageAuth _auth;

    public ProjectsModel(DevelopmentService service, AgentConnectionManager connections, DevelopmentPageAuth auth)
    {
        _service = service;
        _connections = connections;
        _auth = auth;
    }

    public bool Authenticated { get; private set; }
    public bool FeatureEnabled { get; private set; }
    public List<JsonObject> Projects { get; private set; } = [];
    public JsonObject? Selected { get; private set; }
    public JsonObject? Effective { get; private set; }
    public List<(string Field, string Value, string Source)> EffectiveRows { get; private set; } = [];
    public List<(string Value, string Label)> TargetOptions { get; private set; } = [];

    [BindProperty(SupportsGet = true)] public string? ProjectId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty] public string? Alias { get; set; }
    [BindProperty] public long Revision { get; set; }
    [BindProperty] public string? Mode { get; set; }
    [BindProperty] public string? Quality { get; set; }
    [BindProperty] public string? ImplementationPreset { get; set; }
    [BindProperty] public string? FastPreset { get; set; }
    [BindProperty] public string? ReviewPreset { get; set; }
    [BindProperty] public string? ImplementationTarget { get; set; }
    [BindProperty] public string? FastTarget { get; set; }
    [BindProperty] public string? ReviewTarget { get; set; }
    [BindProperty] public string? Integration { get; set; }
    [BindProperty] public string? MaxAttempts { get; set; }
    [BindProperty] public string? TaskDeadlineSeconds { get; set; }
    [BindProperty] public string? ColdStartAllowanceSeconds { get; set; }
    [BindProperty] public string? ReportLimitBytes { get; set; }
    [BindProperty] public bool UseProfileReviewTriggers { get; set; } = true;
    [BindProperty] public List<string> ReviewTriggers { get; set; } = [];
    [BindProperty] public string? RequireReviewBeforeApply { get; set; }
    [BindProperty] public string? ReportBatchRoutine { get; set; }
    [BindProperty] public string? EscalateRepeatedFailures { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return Redirect("/Features/Development/Login?ReturnUrl=" + Uri.EscapeDataString(Request.Path + Request.QueryString));
        Authenticated = true;
        FlashMessage = TempData["StatusMessage"] as string;
        await LoadAsync();
        return Page();
    }

    private async Task LoadAsync()
    {
        var settings = await GetSettingsAsync();
        FeatureEnabled = settings.Enabled;
        try
        {
            var settingsResp = await _service.GetSettingsResponseAsync(_connections.IsAgentOnline, HttpContext.RequestAborted);
            TargetOptions = [];
            var selectors = settingsResp.Selectors;
            if (selectors["presets"] is JsonArray presets)
            {
                foreach (var p in presets.OfType<JsonObject>())
                {
                    var name = p["name"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(name)) TargetOptions.Add(("local:" + name, "local:" + name));
                }
            }
            if (selectors["externalTargets"] is JsonArray ext)
            {
                foreach (var t in ext.OfType<JsonObject>())
                {
                    var alias = t["alias"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(alias))
                        TargetOptions.Add(("external:" + alias, $"external:{alias} ({t["provider"]?.GetValue<string>()}/{t["model"]?.GetValue<string>()})" + (t["enabled"]?.GetValue<bool>() == true ? "" : " (disabled)")));
                }
            }
        }
        catch { TargetOptions = []; }
        var admin = new DevelopmentPrincipal(true, null, null, "dashboard");
        if (FeatureEnabled)
        {
            try
            {
                var list = await _service.ListProjectPreferencesAsync(Search, admin, HttpContext.RequestAborted);
                Projects = (list["projects"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
                if (!string.IsNullOrWhiteSpace(ProjectId))
                {
                    Selected = await _service.GetProjectPreferencesAsync(ProjectId, HttpContext.RequestAborted);
                    ApplySelected();
                    Effective = await _service.GetProjectEffectivePolicyAsync(ProjectId, _connections.IsAgentOnline, admin, HttpContext.RequestAborted);
                    EffectiveRows = [];
                    if (Effective["sources"] is JsonObject sources)
                    {
                        foreach (var kv in sources.OrderBy(k => k.Key))
                        {
                            var val = Effective[kv.Key]?.ToJsonString() ?? "null";
                            if (val.Length > 160) val = val[..160] + "…";
                            EffectiveRows.Add((kv.Key, val, kv.Value?.GetValue<string>() ?? ""));
                        }
                    }
                }
            }
            catch (DevelopmentApiException ex)
            {
                ErrorMessage = $"{ex.Code}: {ex.Message}";
            }
        }
    }

    private void ApplySelected()
    {
        if (Selected is null) return;
        Alias = Selected["projectAlias"]?.GetValue<string?>();
        Revision = Selected["revision"]?.GetValue<long>() ?? 0;
        var o = Selected["overrides"] as JsonObject ?? new JsonObject();
        Mode = o["mode"]?.GetValue<string?>();
        Quality = o["quality"]?.GetValue<string?>();
        ImplementationPreset = o["implementationPreset"]?.GetValue<string?>();
        FastPreset = o["fastPreset"]?.GetValue<string?>();
        ReviewPreset = o["reviewPreset"]?.GetValue<string?>();
        ImplementationTarget = o["implementationTarget"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(ImplementationTarget) && !string.IsNullOrWhiteSpace(ImplementationPreset))
            ImplementationTarget = "local:" + ImplementationPreset;
        FastTarget = o["fastTarget"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(FastTarget) && !string.IsNullOrWhiteSpace(FastPreset))
            FastTarget = "local:" + FastPreset;
        ReviewTarget = o["reviewTarget"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(ReviewTarget) && !string.IsNullOrWhiteSpace(ReviewPreset))
            ReviewTarget = "local:" + ReviewPreset;
        Integration = o["integration"]?.GetValue<string?>();
        MaxAttempts = o["maxAttempts"]?.ToJsonString();
        TaskDeadlineSeconds = o["taskDeadlineSeconds"]?.ToJsonString();
        ColdStartAllowanceSeconds = o["coldStartAllowanceSeconds"]?.ToJsonString();
        ReportLimitBytes = o["reportLimitBytes"]?.ToJsonString();
        UseProfileReviewTriggers = o["reviewTriggers"] is null;
        ReviewTriggers = [];
        if (o["reviewTriggers"] is JsonArray arr)
            foreach (var item in arr)
                if (item is JsonValue v && v.TryGetValue<string>(out var s)) ReviewTriggers.Add(s);
        RequireReviewBeforeApply = o["requireReviewBeforeApply"]?.ToJsonString();
        ReportBatchRoutine = o["reportBatchRoutine"]?.ToJsonString();
        EscalateRepeatedFailures = o["escalateRepeatedFailures"]?.ToJsonString();
    }

    private JsonObject BuildOverrides()
    {
        var o = new JsonObject();
        void AddString(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) o[key] = value.Trim();
        }
        void AddInt(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && int.TryParse(value, out var n)) o[key] = n;
        }
        AddString("mode", Mode);
        AddString("quality", Quality);
        static string? LocalPresetFromTarget(string? target)
        {
            if (string.IsNullOrWhiteSpace(target)) return null;
            var t = target.Trim();
            return t.StartsWith("local:", StringComparison.Ordinal) ? t[6..] : null;
        }
        var implTargetValue = string.IsNullOrWhiteSpace(ImplementationTarget) ? null : ImplementationTarget!.Trim();
        var fastTargetValue = string.IsNullOrWhiteSpace(FastTarget) ? null : FastTarget!.Trim();
        var reviewTargetValue = string.IsNullOrWhiteSpace(ReviewTarget) ? null : ReviewTarget!.Trim();
        if (implTargetValue is not null || fastTargetValue is not null || reviewTargetValue is not null)
        {
            AddString("implementationTarget", implTargetValue);
            AddString("fastTarget", fastTargetValue);
            AddString("reviewTarget", reviewTargetValue);
            AddString("implementationPreset", LocalPresetFromTarget(implTargetValue));
            AddString("fastPreset", LocalPresetFromTarget(fastTargetValue));
            AddString("reviewPreset", LocalPresetFromTarget(reviewTargetValue));
        }
        else
        {
            AddString("implementationPreset", ImplementationPreset);
            AddString("fastPreset", FastPreset);
            AddString("reviewPreset", ReviewPreset);
        }
        AddString("integration", Integration);
        AddInt("maxAttempts", MaxAttempts);
        AddInt("taskDeadlineSeconds", TaskDeadlineSeconds);
        AddInt("coldStartAllowanceSeconds", ColdStartAllowanceSeconds);
        AddInt("reportLimitBytes", ReportLimitBytes);
        AddInt("escalateRepeatedFailures", EscalateRepeatedFailures);
        if (!UseProfileReviewTriggers)
            o["reviewTriggers"] = new JsonArray(ReviewTriggers.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        if (!string.IsNullOrWhiteSpace(RequireReviewBeforeApply) && bool.TryParse(RequireReviewBeforeApply, out var r))
            o["requireReviewBeforeApply"] = r;
        if (!string.IsNullOrWhiteSpace(ReportBatchRoutine) && bool.TryParse(ReportBatchRoutine, out var b))
            o["reportBatchRoutine"] = b;
        return o;
    }

    public async Task<IActionResult> OnPostSaveAsync()
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return Redirect("/Features/Development/Login");
        Authenticated = true;
        try
        {
            if (string.IsNullOrWhiteSpace(ProjectId))
                throw new DevelopmentApiException(400, "project_required", "projectId is required");
            var body = new JsonObject
            {
                ["overrides"] = BuildOverrides(),
                ["expectedRevision"] = Revision,
                ["projectAlias"] = string.IsNullOrWhiteSpace(Alias) ? null : Alias!.Trim()
            };
            await _service.UpdateProjectPreferencesAsync(ProjectId, body, new DevelopmentPrincipal(true, null, null, "dashboard"), HttpContext.RequestAborted);
            TempData["StatusMessage"] = "Project preferences saved.";
            return Redirect("/Features/Development/Projects?ProjectId=" + Uri.EscapeDataString(ProjectId));
        }
        catch (DevelopmentApiException ex)
        {
            ErrorMessage = $"{ex.Code}: {ex.Message}";
        }
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostResetAsync()
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return Redirect("/Features/Development/Login");
        Authenticated = true;
        try
        {
            if (string.IsNullOrWhiteSpace(ProjectId))
                throw new DevelopmentApiException(400, "project_required", "projectId is required");
            var body = new JsonObject { ["expectedRevision"] = Revision };
            await _service.ResetProjectPreferencesAsync(ProjectId, body, new DevelopmentPrincipal(true, null, null, "dashboard"), HttpContext.RequestAborted);
            TempData["StatusMessage"] = "Project overrides reset to inherit global defaults.";
            return Redirect("/Features/Development/Projects?ProjectId=" + Uri.EscapeDataString(ProjectId));
        }
        catch (DevelopmentApiException ex)
        {
            ErrorMessage = $"{ex.Code}: {ex.Message}";
        }
        await LoadAsync();
        return Page();
    }
}
