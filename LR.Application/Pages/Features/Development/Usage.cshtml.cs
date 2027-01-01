using System.Globalization;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Mvc;

using LR.Application.Services;
using LR.Core.Services.Development;

namespace LR.Application.Pages.Features.Development;

public sealed class UsageModel : DevelopmentPageModel
{
    private readonly DevelopmentService _service;
    private readonly DevelopmentPageAuth _auth;

    public UsageModel(DevelopmentService service, DevelopmentPageAuth auth)
    {
        _service = service;
        _auth = auth;
    }

    public bool Authenticated { get; private set; }
    public JsonObject Summary { get; private set; } = new();
    public JsonObject Sessions { get; private set; } = new();
    public JsonObject Drilldown { get; private set; } = new();
    public JsonObject TeacherUsage { get; private set; } = new();
    public JsonObject Baselines { get; private set; } = new();
    public JsonObject Rates { get; private set; } = new();

    [BindProperty(SupportsGet = true)] public string? ProjectId { get; set; }
    [BindProperty(SupportsGet = true)] public string Range { get; set; } = "30d";
    [BindProperty(SupportsGet = true)] public string? From { get; set; }
    [BindProperty(SupportsGet = true)] public string? To { get; set; }
    [BindProperty(SupportsGet = true)] public string? Client { get; set; }
    [BindProperty(SupportsGet = true)] public string? Teacher { get; set; }
    [BindProperty(SupportsGet = true)] public string? Worker { get; set; }
    [BindProperty(SupportsGet = true)] public string? Quality { get; set; }
    [BindProperty(SupportsGet = true)] public string? Outcome { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? SessionId { get; set; }
    [BindProperty(SupportsGet = true)] public int SessionLimit { get; set; } = 50;
    [BindProperty(SupportsGet = true)] public int SessionOffset { get; set; } = 0;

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
        var principal = new DevelopmentPrincipal(true, null, null, "dashboard");
        var ct = HttpContext.RequestAborted;
        try
        {
            Summary = await _service.GetUsageSummaryAsync(ProjectId, Range, From, To, Client, Teacher, Worker, Quality, Outcome, false, principal, ct);
            Sessions = await _service.ListUsageSessionsAsync(ProjectId, Range, From, To, Client, Teacher, Worker, Quality, Outcome, SessionLimit, SessionOffset, principal, ct);
            if (SessionId is { } sid)
                Drilldown = await _service.GetUsageDrilldownAsync(ProjectId, sid, principal, ct);
            TeacherUsage = await _service.ListTeacherUsageAsync(ProjectId, null, 100, 0, principal, ct);
            Baselines = await _service.ListBaselinesAsync(ProjectId, principal, ct);
            Rates = await _service.ListRatesAsync(principal, ct);
        }
        catch (DevelopmentApiException ex)
        {
            ErrorMessage = $"{ex.Code}: {ex.Message}";
        }
    }

    private static string? FormText(IFormCollection form, string key)
    {
        var v = form[key].FirstOrDefault()?.Trim();
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    private static int? FormInt(IFormCollection form, string key)
    {
        return int.TryParse(form[key].FirstOrDefault(), out var n) ? n : null;
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return Redirect("/Features/Development/Login");
        Authenticated = true;
        var form = await Request.ReadFormAsync();
        var action = FormText(form, "action") ?? "";
        var principal = new DevelopmentPrincipal(true, null, null, "dashboard");
        var ct = HttpContext.RequestAborted;
        try
        {
            switch (action)
            {
                case "add-teacher":
                {
                    var body = new JsonObject
                    {
                        ["projectId"] = FormText(form, "ProjectId"),
                        ["sessionId"] = FormText(form, "SessionId"),
                        ["teacherClient"] = FormText(form, "TeacherClient"),
                        ["teacherModel"] = FormText(form, "TeacherModel"),
                        ["provider"] = FormText(form, "Provider"),
                        ["measurementKind"] = FormText(form, "MeasurementKind") ?? "manual_total",
                        ["windowStart"] = FormText(form, "WindowStart"),
                        ["windowEnd"] = FormText(form, "WindowEnd"),
                        ["completeness"] = FormText(form, "Completeness") ?? "complete",
                        ["input"] = FormInt(form, "Input") ?? 0,
                        ["output"] = FormInt(form, "Output") ?? 0,
                        ["reasoning"] = FormInt(form, "Reasoning") ?? 0,
                        ["cacheRead"] = FormInt(form, "CacheRead") ?? 0,
                        ["cacheWrite"] = FormInt(form, "CacheWrite") ?? 0
                    };
                    if (FormText(form, "TaskId") is { } tid) body["taskId"] = tid;
                    if (FormText(form, "SeriesId") is { } series) body["seriesId"] = series;
                    if (FormInt(form, "Sequence") is { } seq) body["sequence"] = seq;
                    if (FormText(form, "IdempotencyKey") is { } idem) body["idempotencyKey"] = idem;
                    var res = await _service.AddTeacherUsageAsync(body, principal, ct);
                    FlashMessage = $"Teacher usage recorded ({res["record"]?["id"]}); user-reported.";
                    break;
                }
                case "import-teacher":
                {
                    var raw = form["FixtureJson"].FirstOrDefault() ?? "";
                    JsonObject? body;
                    try { body = JsonNode.Parse(raw) as JsonObject; } catch { body = null; }
                    if (body is null) throw new DevelopmentApiException(400, "invalid_json", "fixture must be a JSON object");
                    var res = await _service.ImportTeacherUsageAsync(body, principal, ct);
                    FlashMessage = $"Imported {res["created"]} teacher usage record(s); {res["deduplicated"]} deduplicated (user-reported counters only).";
                    break;
                }
                case "correct-teacher":
                {
                    if (!Guid.TryParse(FormText(form, "RecordId"), out var rid))
                        throw new DevelopmentApiException(400, "record_required", "record id is required");
                    var body = new JsonObject();
                    if (FormInt(form, "Input") is { } i) body["input"] = i;
                    if (FormInt(form, "Output") is { } o) body["output"] = o;
                    if (FormInt(form, "Reasoning") is { } r) body["reasoning"] = r;
                    if (FormInt(form, "CacheRead") is { } cr) body["cacheRead"] = cr;
                    if (FormInt(form, "CacheWrite") is { } cw) body["cacheWrite"] = cw;
                    if (FormText(form, "Completeness") is { } comp) body["completeness"] = comp;
                    var res = await _service.CorrectTeacherUsageAsync(rid, body, principal, ct);
                    FlashMessage = $"Correction recorded ({res["record"]?["id"]}) and original superseded.";
                    break;
                }
                case "delete-teacher":
                {
                    if (!Guid.TryParse(FormText(form, "RecordId"), out var rid))
                        throw new DevelopmentApiException(400, "record_required", "record id is required");
                    await _service.DeleteTeacherUsageAsync(rid, principal, ct);
                    FlashMessage = "Teacher usage record deleted.";
                    break;
                }
                case "add-baseline":
                {
                    var raw = form["BaselineJson"].FirstOrDefault() ?? "";
                    JsonObject? body;
                    try { body = JsonNode.Parse(raw) as JsonObject; } catch { body = null; }
                    if (body is null) throw new DevelopmentApiException(400, "invalid_json", "baseline must be a JSON object");
                    var res = await _service.CreateBaselineAsync(body, principal, ct);
                    FlashMessage = $"Baseline created ({res["baseline"]?["id"]}).";
                    break;
                }
                case "delete-baseline":
                {
                    if (!Guid.TryParse(FormText(form, "BaselineId"), out var bid))
                        throw new DevelopmentApiException(400, "baseline_required", "baseline id is required");
                    await _service.DeleteBaselineAsync(bid, principal, ct);
                    FlashMessage = "Baseline deleted.";
                    break;
                }
                case "compare":
                {
                    var body = new JsonObject
                    {
                        ["projectId"] = FormText(form, "CompareProjectId"),
                        ["sessionId"] = FormText(form, "CompareSessionId"),
                        ["baselineId"] = FormText(form, "CompareBaselineId")
                    };
                    var res = await _service.CompareSavingsAsync(body, principal, ct);
                    FlashMessage = res["status"]?.GetValue<string>() == "matched"
                        ? $"Comparison saved: estimated teacher savings {res["savings"]?["estimatedTeacherSavings"]} tokens."
                        : $"Comparison saved as unavailable: {res["reason"]}.";
                    break;
                }
                case "add-rate":
                {
                    var body = new JsonObject
                    {
                        ["provider"] = FormText(form, "RateProvider"),
                        ["model"] = FormText(form, "RateModel"),
                        ["currency"] = FormText(form, "RateCurrency") ?? "USD",
                        ["effectiveDate"] = FormText(form, "RateEffectiveDate"),
                        ["inputPerMillion"] = double.TryParse(form["RateInput"].FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ip) ? ip : 0,
                        ["outputPerMillion"] = double.TryParse(form["RateOutput"].FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var op) ? op : 0
                    };
                    if (double.TryParse(form["RateCacheRead"].FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cr)) body["cacheReadPerMillion"] = cr;
                    if (double.TryParse(form["RateCacheWrite"].FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cw)) body["cacheWritePerMillion"] = cw;
                    var res = await _service.AddRateAsync(body, principal, ct);
                    FlashMessage = $"Rate added ({res["rate"]?["id"]}) for {res["rate"]?["provider"]}/{res["rate"]?["model"]}.";
                    break;
                }
                case "delete-rate":
                {
                    if (!Guid.TryParse(FormText(form, "RateId"), out var rid))
                        throw new DevelopmentApiException(400, "rate_required", "rate id is required");
                    await _service.DeleteRateAsync(rid, principal, ct);
                    FlashMessage = "Rate deleted.";
                    break;
                }
                case "backfill":
                {
                    var res = await _service.BackfillUsageAsync(new JsonObject(), principal, ct);
                    FlashMessage = res["enabled"]?.GetValue<bool>() == false
                        ? "Usage history is disabled (opt-out); backfill skipped."
                        : $"Usage backfill complete: {res["created"]} created, {res["existing"]} existing, {res["legacyPartial"]} legacy partial.";
                    break;
                }
                case "cleanup":
                {
                    var body = new JsonObject();
                    var dry = form["CleanupDryRun"].FirstOrDefault();
                    body["dryRun"] = dry is "true" or "on" or "1";
                    var res = await _service.CleanupUsageAsync(body, principal, ct);
                    FlashMessage = $"Retention cleanup {(res["dryRun"]?.GetValue<bool>() == true ? "(dry run) " : "")}: {res["deletedUsageRecords"]} usage, {res["deletedTeacherUsage"]} teacher, {res["deletedComparisons"]} comparisons.";
                    break;
                }
                case "delete-project":
                {
                    var pid = FormText(form, "DeleteProjectId");
                    if (string.IsNullOrWhiteSpace(pid)) throw new DevelopmentApiException(400, "project_id_required", "projectId is required");
                    var res = await _service.DeleteProjectUsageAsync(pid, principal, ct);
                    FlashMessage = $"Deleted project usage history for {pid}: {res["deletedUsageRecords"]} usage, {res["deletedTeacherUsage"]} teacher, {res["deletedComparisons"]} comparisons, {res["deletedBaselines"]} baselines.";
                    break;
                }
                default:
                    throw new DevelopmentApiException(400, "unknown_action", $"unknown action '{action}'");
            }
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

    public async Task<IActionResult> OnGetExportAsync(string format)
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return Redirect("/Features/Development/Login");
        try
        {
            var principal = new DevelopmentPrincipal(true, null, null, "dashboard");
            var (contentType, content, fileName) = await _service.BuildUsageExportAsync(
                ProjectId, Range, From, To, Client, Teacher, Worker, Quality, Outcome, format, principal, HttpContext.RequestAborted);
            return File(System.Text.Encoding.UTF8.GetBytes(content), contentType, fileName);
        }
        catch (DevelopmentApiException ex)
        {
            ErrorMessage = $"{ex.Code}: {ex.Message}";
            Authenticated = true;
            await LoadAsync();
            return Page();
        }
    }

    public string QueryStringForRange() => Request.QueryString.Value ?? "";

}
