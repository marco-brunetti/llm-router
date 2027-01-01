using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Mvc;

using LR.Application.Services;
using LR.Core.Services.Development;

namespace LR.Application.Pages.Features.Development;

public sealed class TasksModel : DevelopmentPageModel
{
    private readonly DevelopmentService _service;
    private readonly DevelopmentPageAuth _auth;

    public TasksModel(DevelopmentService service, DevelopmentPageAuth auth)
    {
        _service = service;
        _auth = auth;
    }

    public bool Authenticated { get; private set; }
    public bool FeatureEnabled { get; private set; }
    public List<JsonObject> Tasks { get; private set; } = [];
    public JsonObject? Selected { get; private set; }

    [BindProperty(SupportsGet = true)] public string? Id { get; set; }
    [BindProperty(SupportsGet = true)] public string? StateFilter { get; set; }
    [BindProperty(SupportsGet = true)] public string? ProjectFilter { get; set; }
    [BindProperty(SupportsGet = true)] public string? KindFilter { get; set; }
    [BindProperty] public Guid TaskId { get; set; }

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
        if (!FeatureEnabled) return;
        var admin = new DevelopmentPrincipal(true, null, null, "dashboard");
        try
        {
            var list = await _service.ListTasksAsync(string.IsNullOrWhiteSpace(ProjectFilter) ? null : ProjectFilter, null,
                string.IsNullOrWhiteSpace(StateFilter) ? null : StateFilter, 200, admin, HttpContext.RequestAborted);
            Tasks = (list["tasks"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (!string.IsNullOrWhiteSpace(KindFilter))
                Tasks = Tasks.Where(t => (t["kind"]?.GetValue<string>() ?? "") == KindFilter).ToList();
            if (!string.IsNullOrWhiteSpace(Id) && Guid.TryParse(Id, out var tid))
                Selected = await _service.GetTaskAsync(tid, admin, HttpContext.RequestAborted);
        }
        catch (DevelopmentApiException ex)
        {
            ErrorMessage = $"{ex.Code}: {ex.Message}";
        }
    }

    public async Task<IActionResult> OnPostCancelAsync()
    {
        return await ControlAsync("cancel");
    }

    public async Task<IActionResult> OnPostPauseAsync()
    {
        return await ControlAsync("pause");
    }

    public async Task<IActionResult> OnPostResumeAsync()
    {
        return await ControlAsync("resume");
    }

    private async Task<IActionResult> ControlAsync(string action)
    {
        if (!_auth.IsAuthenticated(HttpContext))
            return Redirect("/Features/Development/Login");
        try
        {
            if (TaskId == Guid.Empty)
                throw new DevelopmentApiException(400, "task_required", "task id is required");
            await _service.ControlTaskAsync(TaskId, action, new JsonObject(), new DevelopmentPrincipal(true, null, null, "dashboard"), HttpContext.RequestAborted);
            TempData["StatusMessage"] = action == "cancel" ? "Cancellation requested; the bridge will confirm or report unknown." : $"{action} requested.";
            return Redirect("/Features/Development/Tasks?Id=" + TaskId);
        }
        catch (DevelopmentApiException ex)
        {
            ErrorMessage = $"{ex.Code}: {ex.Message}";
            await LoadAsync();
            return Page();
        }
    }

    public static string Text(JsonNode? node, params string[] path)
    {
        var cur = node;
        foreach (var key in path)
        {
            if (cur is not JsonObject obj || !obj.TryGetPropertyValue(key, out var next))
                return "";
            cur = next;
        }
        if (cur is null) return "";
        if (cur is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return cur.ToJsonString();
    }

    public static string BoolText(JsonNode? node, params string[] path)
    {
        var cur = node;
        foreach (var key in path)
        {
            if (cur is not JsonObject obj || !obj.TryGetPropertyValue(key, out var next)) return "—";
            cur = next;
        }
        if (cur is JsonValue v && v.TryGetValue<bool>(out var b)) return b ? "yes" : "no";
        return "—";
    }
}
