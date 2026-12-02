using System.Text.Json;

using LR.Core.Interfaces;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace LR.Application.Pages.Features.Servers;

[IgnoreAntiforgeryToken]
public class ServerActionsModel : PageModel
{
    private readonly IServerManager _serverManager;
    private readonly LR.Core.Services.ServerLifecycleService _lifecycle;

    public ServerActionsModel(IServerManager serverManager, LR.Core.Services.ServerLifecycleService lifecycle)
    {
        _serverManager = serverManager;
        _lifecycle = lifecycle;
    }

    [BindProperty(SupportsGet = false)]
    public Guid InstanceId { get; set; }

    /// <summary>
    /// The server command to execute (Start/Stop/Disable/Enable). Named "Command" to avoid
    /// conflicting with the built-in PageModel.Action property.
    /// </summary>
    [BindProperty(SupportsGet = false)]
    public string Command { get; set; } = string.Empty;

    [BindProperty(SupportsGet = false)]
    public string? Reason { get; set; }

    public async Task<IActionResult> OnPostAsync()
    {
        try
        {
            switch (Command.ToUpperInvariant())
            {
                case "START":
                    return await HandleStart();
                case "STOP":
                    return await HandleStop();
                case "DISABLE":
                    return await HandleDisable(stop: false);
                case "DISABLESTOP":
                    return await HandleDisable(stop: true);
                case "ENABLE":
                    return await HandleEnable();
                default:
                    return JsonResult(new { success = false, message = $"Unknown action: {Command}" });
            }
        }
        catch (Exception ex)
        {
            return JsonResult(new { success = false, message = ex.Message });
        }
    }

    private async Task<IActionResult> HandleStart()
    {
        var started = await _serverManager.StartAsync(InstanceId);
        if (!started)
        {
            return JsonResult(new { success = false, message = "Server failed to start" });
        }
        return JsonResult(new { success = true, message = "Server started successfully" });
    }

    private async Task<IActionResult> HandleStop()
    {
        await _serverManager.StopAsync(InstanceId);
        return JsonResult(new { success = true, message = "Server stopped successfully" });
    }

    private async Task<IActionResult> HandleDisable(bool stop)
    {
        await _lifecycle.SetEnabledAsync(InstanceId, enabled: false, stop: stop, Reason, HttpContext.RequestAborted);
        return JsonResult(new
        {
            success = true,
            message = stop
                ? "Server disabled; it will stop after in-flight work drains (or the drain timeout)."
                : "Server disabled for new inference."
        });
    }

    private async Task<IActionResult> HandleEnable()
    {
        await _lifecycle.SetEnabledAsync(InstanceId, enabled: true, stop: false, reason: null, HttpContext.RequestAborted);
        return JsonResult(new { success = true, message = "Server enabled for inference." });
    }

    private IActionResult JsonResult(object data)
    {
        return Content(JsonSerializer.Serialize(data), "application/json");
    }
}

