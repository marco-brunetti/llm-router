using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

using LR.Application.Agents;
using LR.Application.Services;
using LR.Core.Services.Development;

namespace LR.Application.Pages.Features.Development;

public sealed class SettingsModel : DevelopmentPageModel
{
    private readonly DevelopmentService _service;
    private readonly AgentConnectionManager _connections;
    private readonly DevelopmentPageAuth _auth;
    private readonly DevelopmentHostInstaller _installer;

    public SettingsModel(DevelopmentService service, AgentConnectionManager connections, DevelopmentPageAuth auth,
        DevelopmentHostInstaller installer)
    {
        _service = service;
        _connections = connections;
        _auth = auth;
        _installer = installer;
    }

    public bool Authenticated { get; private set; }
    public bool HostInstallerAvailable => _installer.Available;
    public string? ClientInstallClient { get; private set; }
    public bool? ClientInstallOk { get; private set; }
    public string? ClientInstallError { get; private set; }
    public List<string> ClientInstallActions { get; } = [];
    public List<string> ClientInstallNotes { get; } = [];
    public JsonObject Settings { get; private set; } = new();
    public JsonObject Selectors { get; private set; } = new();
    public JsonObject Effective { get; private set; } = new();
    public List<JsonObject> Presets { get; private set; } = [];
    public List<JsonObject> ExternalTargets { get; private set; } = [];
    public List<(string Field, string Value, string Source)> EffectiveRows { get; private set; } = [];

    [BindProperty] public bool EnableFeature { get; set; }
    [BindProperty] public string DefaultMode { get; set; } = "teacher-led";
    [BindProperty] public string DefaultQuality { get; set; } = "balanced";
    [BindProperty] public string DefaultTeacherEffort { get; set; } = "standard";
    [BindProperty] public string? ImplementationPreset { get; set; }
    [BindProperty] public string? FastPreset { get; set; }
    [BindProperty] public string? ReviewPreset { get; set; }
    [BindProperty] public string? ImplementationTarget { get; set; }
    [BindProperty] public string? FastTarget { get; set; }
    [BindProperty] public string? ReviewTarget { get; set; }
    [BindProperty] public bool ExternalEnabled { get; set; }
    [BindProperty] public bool UsageHistoryEnabled { get; set; } = true;
    [BindProperty] public int UsageHistoryRetentionDays { get; set; } = 365;
    [BindProperty] public string Integration { get; set; } = "review-before-apply";
    [BindProperty] public int MaxAttempts { get; set; } = 3;
    [BindProperty] public int TaskDeadlineSeconds { get; set; } = 1800;
    [BindProperty] public int ColdStartAllowanceSeconds { get; set; } = 300;
    [BindProperty] public int ReportLimitBytes { get; set; } = 4096;
    [BindProperty] public bool UseProfileReviewTriggers { get; set; }
    [BindProperty] public List<string> ReviewTriggers { get; set; } = [];
    [BindProperty] public string? RequireReviewBeforeApply { get; set; }
    [BindProperty] public string? ReportBatchRoutine { get; set; }
    [BindProperty] public string? EscalateRepeatedFailures { get; set; }
    [BindProperty] public int EvidenceRetentionDays { get; set; } = 7;
    [BindProperty] public bool AllowLanAdmin { get; set; }
    [BindProperty] public long Revision { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return Redirect("/Features/Development/Login?ReturnUrl=" + Uri.EscapeDataString(Request.Path));
        Authenticated = true;
        FlashMessage = TempData["StatusMessage"] as string;
        await LoadAsync();
        return Page();
    }

    private async Task LoadAsync()
    {
        var response = await _service.GetSettingsResponseAsync(_connections.IsAgentOnline, HttpContext.RequestAborted);
        Settings = response.Settings;
        Selectors = response.Selectors;
        Effective = response.EffectiveGlobal;
        Presets = (Selectors["presets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        ExternalTargets = (Selectors["externalTargets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        EffectiveRows = [];
        if (Effective["sources"] is JsonObject sources)
        {
            foreach (var kv in sources.OrderBy(k => k.Key))
            {
                var value = Effective[kv.Key]?.ToJsonString() ?? "null";
                if (value.Length > 160) value = value[..160] + "…";
                EffectiveRows.Add((kv.Key, value, kv.Value?.GetValue<string>() ?? ""));
            }
        }
        ApplySettings();
    }

    private void ApplySettings()
    {
        EnableFeature = Settings["enabled"]?.GetValue<bool>() ?? false;
        DefaultMode = Settings["defaultMode"]?.GetValue<string>() ?? "teacher-led";
        DefaultQuality = Settings["defaultQuality"]?.GetValue<string>() ?? "balanced";
        DefaultTeacherEffort = Settings["defaultTeacherEffort"]?.GetValue<string>() ?? "standard";
        ImplementationPreset = Settings["implementationPreset"]?.GetValue<string?>();
        FastPreset = Settings["fastPreset"]?.GetValue<string?>();
        ReviewPreset = Settings["reviewPreset"]?.GetValue<string?>();
        ImplementationTarget = Settings["implementationTarget"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(ImplementationTarget) && !string.IsNullOrWhiteSpace(ImplementationPreset))
            ImplementationTarget = "local:" + ImplementationPreset;
        FastTarget = Settings["fastTarget"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(FastTarget) && !string.IsNullOrWhiteSpace(FastPreset))
            FastTarget = "local:" + FastPreset;
        ReviewTarget = Settings["reviewTarget"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(ReviewTarget) && !string.IsNullOrWhiteSpace(ReviewPreset))
            ReviewTarget = "local:" + ReviewPreset;
        ExternalEnabled = Settings["externalEnabled"]?.GetValue<bool>() ?? false;
        UsageHistoryEnabled = Settings["usageHistoryEnabled"]?.GetValue<bool>() ?? true;
        UsageHistoryRetentionDays = Settings["usageHistoryRetentionDays"]?.GetValue<int>() ?? 365;
        Integration = Settings["integration"]?.GetValue<string>() ?? "review-before-apply";
        MaxAttempts = Settings["maxAttempts"]?.GetValue<int>() ?? 3;
        TaskDeadlineSeconds = Settings["taskDeadlineSeconds"]?.GetValue<int>() ?? 1800;
        ColdStartAllowanceSeconds = Settings["coldStartAllowanceSeconds"]?.GetValue<int>() ?? 300;
        ReportLimitBytes = Settings["reportLimitBytes"]?.GetValue<int>() ?? 4096;
        EvidenceRetentionDays = Settings["evidenceRetentionDays"]?.GetValue<int>() ?? 7;
        AllowLanAdmin = Settings["allowLanAdmin"]?.GetValue<bool>() ?? false;
        Revision = Settings["revision"]?.GetValue<long>() ?? 1;
        ReviewTriggers = [];
        UseProfileReviewTriggers = Settings["reviewTriggers"] is null;
        if (Settings["reviewTriggers"] is JsonArray arr)
            foreach (var item in arr)
                if (item is JsonValue v && v.TryGetValue<string>(out var s)) ReviewTriggers.Add(s);
        RequireReviewBeforeApply = BoolString(Settings["requireReviewBeforeApply"]);
        ReportBatchRoutine = BoolString(Settings["reportBatchRoutine"]);
        EscalateRepeatedFailures = Settings["escalateRepeatedFailures"]?.ToJsonString();
    }

    private static string BoolString(JsonNode? node)
    {
        if (node is null) return "";
        return node.GetValue<bool>() ? "true" : "false";
    }

    private static JsonNode? ParseNullableBool(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim().ToLowerInvariant() switch
        {
            "true" => JsonValue.Create(true),
            "false" => JsonValue.Create(false),
            _ => null
        };
    }

    public async Task<IActionResult> OnPostAsync(string action)
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return Redirect("/Features/Development/Login?ReturnUrl=" + Uri.EscapeDataString(Request.Path));
        Authenticated = true;
        try
        {
            if (action == "reset")
            {
                var body = new JsonObject { ["expectedRevision"] = Revision };
                await _service.ResetSettingsAsync(body, new DevelopmentPrincipal(true, null, null, "dashboard"), HttpContext.RequestAborted);
                TempData["StatusMessage"] = "Settings reset to built-in defaults (feature disabled).";
                return Redirect("/Features/Development/Settings");
            }
            var formV2 = Request.Form["FormVersion"].FirstOrDefault() == "2";
            if (formV2 && string.IsNullOrWhiteSpace(ImplementationTarget) && !string.IsNullOrWhiteSpace(ImplementationPreset))
                ImplementationTarget = "local:" + ImplementationPreset.Trim();
            static string? PresetFromTarget(string? target)
            {
                if (string.IsNullOrWhiteSpace(target)) return null;
                var t = target.Trim();
                return t.StartsWith("local:", StringComparison.Ordinal) ? t[6..] : null;
            }
            var update = new JsonObject
            {
                ["enabled"] = EnableFeature,
                ["defaultMode"] = DefaultMode,
                ["defaultQuality"] = DefaultQuality,
                ["defaultTeacherEffort"] = DefaultTeacherEffort,
                ["implementationPreset"] = formV2
                    ? (string.IsNullOrWhiteSpace(ImplementationTarget) ? (string.IsNullOrWhiteSpace(ImplementationPreset) ? null : ImplementationPreset!.Trim()) : PresetFromTarget(ImplementationTarget))
                    : (string.IsNullOrWhiteSpace(ImplementationPreset) ? null : ImplementationPreset!.Trim()),
                ["fastPreset"] = formV2
                    ? PresetFromTarget(FastTarget)
                    : (string.IsNullOrWhiteSpace(FastPreset) ? null : FastPreset!.Trim()),
                ["reviewPreset"] = formV2
                    ? PresetFromTarget(ReviewTarget)
                    : (string.IsNullOrWhiteSpace(ReviewPreset) ? null : ReviewPreset!.Trim()),
                ["integration"] = Integration,
                ["maxAttempts"] = MaxAttempts,
                ["taskDeadlineSeconds"] = TaskDeadlineSeconds,
                ["coldStartAllowanceSeconds"] = ColdStartAllowanceSeconds,
                ["reportLimitBytes"] = ReportLimitBytes,
                ["evidenceRetentionDays"] = EvidenceRetentionDays,
                ["allowLanAdmin"] = AllowLanAdmin,
                ["reviewTriggers"] = UseProfileReviewTriggers ? null : new JsonArray(ReviewTriggers.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                ["requireReviewBeforeApply"] = ParseNullableBool(RequireReviewBeforeApply),
                ["reportBatchRoutine"] = ParseNullableBool(ReportBatchRoutine),
                ["escalateRepeatedFailures"] = int.TryParse(EscalateRepeatedFailures, out var n) ? n : null,
                ["expectedRevision"] = Revision
            };
            if (formV2)
            {
                update["implementationTarget"] = string.IsNullOrWhiteSpace(ImplementationTarget) ? null : ImplementationTarget!.Trim();
                update["fastTarget"] = string.IsNullOrWhiteSpace(FastTarget) ? null : FastTarget!.Trim();
                update["reviewTarget"] = string.IsNullOrWhiteSpace(ReviewTarget) ? null : ReviewTarget!.Trim();
                update["externalEnabled"] = ExternalEnabled;
                update["usageHistoryEnabled"] = UsageHistoryEnabled;
                update["usageHistoryRetentionDays"] = UsageHistoryRetentionDays;
            }
            await _service.UpdateSettingsAsync(update, new DevelopmentPrincipal(true, null, null, "dashboard"), HttpContext.RequestAborted);
            TempData["StatusMessage"] = "Settings saved.";
            return Redirect("/Features/Development/Settings");
        }
        catch (DevelopmentApiException ex)
        {
            ErrorMessage = $"{ex.Code}: {ex.Message}";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostInstallClientAsync(string? client)
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return Redirect("/Features/Development/Login?ReturnUrl=" + Uri.EscapeDataString(Request.Path));
        Authenticated = true;
        ClientInstallClient = (client ?? "").Trim().ToLowerInvariant();
        ClientInstallActions.Clear();
        ClientInstallNotes.Clear();
        try
        {
            var result = await _installer.InstallClientAsync(ClientInstallClient, HttpContext.RequestAborted);
            ClientInstallOk = result["ok"]?.GetValue<bool>() ?? false;
            if (result["actions"] is JsonArray actions)
                foreach (var item in actions)
                    if (item is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                        ClientInstallActions.Add(text);
            if (result["plugin"] is JsonObject plugin)
            {
                if (plugin["reloadInstructions"] is JsonValue ri && ri.TryGetValue<string>(out var reload) && !string.IsNullOrWhiteSpace(reload))
                    ClientInstallNotes.Add(reload);
                if (plugin["hookTrustRequired"]?.GetValue<bool>() == true)
                    ClientInstallNotes.Add("Codex hook trust approval is required in Codex; the installer does not bypass hook trust.");
            }
            if (result["refreshInstructions"] is JsonValue rf && rf.TryGetValue<string>(out var refresh) && !string.IsNullOrWhiteSpace(refresh))
                ClientInstallNotes.Add(refresh);
            if (ClientInstallOk != true)
            {
                var code = result["error"]?.GetValue<string>() ?? "install_failed";
                var detail = result["detail"]?.GetValue<string>();
                ClientInstallError = string.IsNullOrWhiteSpace(detail) ? code : $"{code}: {detail}";
                ErrorMessage = $"Client integration install failed: {ClientInstallError}";
            }
            else
            {
                FlashMessage = ClientInstallClient == "opencode"
                    ? "OpenCode integration installed/updated. Reload or reconnect the OpenCode location manually; active sessions are not restarted."
                    : "Codex integration installed/updated. Reconnect/restart Codex and approve/trust the managed hook when prompted; active sessions are not restarted.";
            }
        }
        catch (Exception ex)
        {
            ClientInstallOk = false;
            ClientInstallError = ex.Message;
            ErrorMessage = $"Client integration install failed: {ex.Message}";
        }
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostTeacherEffortAsync(string? defaultTeacherEffort, long expectedRevision)
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return new JsonResult(new { ok = false, error = "Not signed in. Reload and sign in again." }) { StatusCode = StatusCodes.Status401Unauthorized };
        if (defaultTeacherEffort is not ("standard" or "economy"))
            return new JsonResult(new { ok = false, error = "Invalid teacher effort." }) { StatusCode = StatusCodes.Status400BadRequest };
        if (expectedRevision <= 0)
            return new JsonResult(new { ok = false, error = "Missing settings revision." }) { StatusCode = StatusCodes.Status400BadRequest };
        try
        {
            var update = new JsonObject
            {
                ["defaultTeacherEffort"] = defaultTeacherEffort,
                ["expectedRevision"] = expectedRevision
            };
            var saved = await _service.UpdateSettingsAsync(update, new DevelopmentPrincipal(true, null, null, "dashboard"), HttpContext.RequestAborted);
            // Keep the revision returned by this write.
            var revision = saved["settings"]?["revision"]?.GetValue<long>();
            if (revision is null || revision.Value <= 0)
                return new JsonResult(new { ok = false, error = "Saved, but could not read the new settings revision. Reload before saving again." }) { StatusCode = StatusCodes.Status500InternalServerError };
            return new JsonResult(new { ok = true, revision, message = "Teacher effort saved." });
        }
        catch (DevelopmentApiException ex)
        {
            return new JsonResult(new { ok = false, error = $"{ex.Code}: {ex.Message}" }) { StatusCode = StatusCodes.Status400BadRequest };
        }
        catch (Exception)
        {
            return new JsonResult(new { ok = false, error = "Could not save teacher effort." }) { StatusCode = StatusCodes.Status500InternalServerError };
        }
    }
}
