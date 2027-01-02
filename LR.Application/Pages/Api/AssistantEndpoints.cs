using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Antiforgery;

using LR.Application.Services.Assistant;

namespace LR.Application.Pages.Api;

/// <summary>
/// Admin-listener-only endpoints for the in-page router assistant. Never added to
/// <see cref="Program"/>'s IsRoutingApiPath allowlist, so the split routing port does not expose
/// them. Every POST requires same-origin/Host validation and an antiforgery token; write actions
/// additionally require the local admin cookie (AssistantAdminAuth) plus per-action confirmation.
/// </summary>
public static class AssistantEndpoints
{
    private const int MaxBodyBytes = 64 * 1024;

    public static IEndpointRouteBuilder MapAssistantEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/assistant");
        group.MapGet("/config", HandleConfig);
        group.MapPost("/chat", HandleChat);
        group.MapPost("/approve", HandleApprove);
        group.MapPost("/reset", HandleReset);
        group.MapPost("/unlock", HandleUnlock);
        group.MapPost("/lock", HandleLock);
        return app;
    }

    private static async Task<IResult> HandleConfig(
        HttpContext http,
        Microsoft.Extensions.Options.IOptionsMonitor<AssistantOptions> options,
        IAntiforgery antiforgery,
        RouterAssistantService service,
        CancellationToken ct)
    {
        if (!options.CurrentValue.Enabled)
            return Results.Json(new { enabled = false });
        var guard = await GuardAsync(http, options, antiforgery, validateCsrf: false);
        if (guard is not null) return guard;
        try
        {
            var config = await service.GetClientConfigAsync(http, ct);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(config);
        }
        catch (OperationCanceledException) { return Results.Empty; }
        catch (AssistantRequestException ex) { return Error(ex.StatusCode, ex.Code, ex.Message); }
        catch
        {
            return Error(500, "assistant_error", "Could not load assistant configuration.");
        }
    }

    private static async Task<IResult> HandleChat(
        HttpContext http,
        Microsoft.Extensions.Options.IOptionsMonitor<AssistantOptions> options,
        IAntiforgery antiforgery,
        RouterAssistantService service,
        Microsoft.Extensions.Logging.ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var guard = await GuardAsync(http, options, antiforgery, validateCsrf: true);
        if (guard is not null) return guard;
        AssistantChatRequest? req;
        try { req = await ReadJsonAsync<AssistantChatRequest>(http.Request, ct); }
        catch (AssistantRequestException ex) { return Error(ex.StatusCode, ex.Code, ex.Message); }
        if (req is null) return Error(400, "invalid_json", "Request body is not valid JSON.");
        try
        {
            await service.StreamChatAsync(http, req, ct);
            return Results.Empty;
        }
        catch (AssistantRequestException ex) when (!http.Response.HasStarted)
        {
            return Error(ex.StatusCode, ex.Code, ex.Message);
        }
        catch (OperationCanceledException)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (!http.Response.HasStarted)
        {
            loggerFactory.CreateLogger("Assistant").LogError(ex, "Assistant chat failed before streaming");
            return Error(500, "assistant_error", "Assistant request failed.");
        }
        catch
        {
            return Results.Empty;
        }
    }

    private static async Task<IResult> HandleApprove(
        HttpContext http,
        Microsoft.Extensions.Options.IOptionsMonitor<AssistantOptions> options,
        IAntiforgery antiforgery,
        RouterAssistantService service,
        Microsoft.Extensions.Logging.ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var guard = await GuardAsync(http, options, antiforgery, validateCsrf: true);
        if (guard is not null) return guard;
        AssistantApproveRequest? req;
        try { req = await ReadJsonAsync<AssistantApproveRequest>(http.Request, ct); }
        catch (AssistantRequestException ex) { return Error(ex.StatusCode, ex.Code, ex.Message); }
        if (req is null) return Error(400, "invalid_json", "Request body is not valid JSON.");
        try
        {
            await service.StreamApproveAsync(http, req, ct);
            return Results.Empty;
        }
        catch (AssistantRequestException ex) when (!http.Response.HasStarted)
        {
            return Error(ex.StatusCode, ex.Code, ex.Message);
        }
        catch (OperationCanceledException)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (!http.Response.HasStarted)
        {
            loggerFactory.CreateLogger("Assistant").LogError(ex, "Assistant approval failed before streaming");
            return Error(500, "assistant_error", "Assistant request failed.");
        }
        catch
        {
            return Results.Empty;
        }
    }

    private static async Task<IResult> HandleReset(
        HttpContext http,
        Microsoft.Extensions.Options.IOptionsMonitor<AssistantOptions> options,
        IAntiforgery antiforgery,
        RouterAssistantService service,
        CancellationToken ct)
    {
        var guard = await GuardAsync(http, options, antiforgery, validateCsrf: true);
        if (guard is not null) return guard;
        AssistantResetRequest? req;
        try { req = await ReadJsonAsync<AssistantResetRequest>(http.Request, ct); }
        catch (AssistantRequestException ex) { return Error(ex.StatusCode, ex.Code, ex.Message); }
        try
        {
            return Results.Json(await service.ResetAsync(req ?? new AssistantResetRequest(), ct));
        }
        catch (OperationCanceledException) { return Results.Empty; }
        catch (Exception ex)
        {
            return Error(500, "assistant_error", "Could not reset conversation: " + ex.Message);
        }
    }

    private static async Task<IResult> HandleUnlock(
        HttpContext http,
        Microsoft.Extensions.Options.IOptionsMonitor<AssistantOptions> options,
        IAntiforgery antiforgery,
        AssistantAdminAuth auth,
        CancellationToken ct)
    {
        var guard = await GuardAsync(http, options, antiforgery, validateCsrf: true);
        if (guard is not null) return guard;
        AssistantUnlockRequest? req;
        try { req = await ReadJsonAsync<AssistantUnlockRequest>(http.Request, ct); }
        catch (AssistantRequestException ex) { return Error(ex.StatusCode, ex.Code, ex.Message); }
        if (req is null || string.IsNullOrWhiteSpace(req.Token))
            return Error(400, "token_required", "Admin token is required.");
        if (!auth.TryUnlock(http, req.Token))
            return Error(401, "invalid_token", "Invalid admin token.");
        await Task.CompletedTask;
        return Results.Json(new { ok = true });
    }

    private static async Task<IResult> HandleLock(
        HttpContext http,
        Microsoft.Extensions.Options.IOptionsMonitor<AssistantOptions> options,
        IAntiforgery antiforgery,
        AssistantAdminAuth auth,
        CancellationToken ct)
    {
        var guard = await GuardAsync(http, options, antiforgery, validateCsrf: true);
        if (guard is not null) return guard;
        auth.SignOut(http);
        await Task.CompletedTask;
        return Results.Json(new { ok = true });
    }

    // ---------- guard / body helpers ----------

    private static async Task<IResult?> GuardAsync(
        HttpContext http,
        Microsoft.Extensions.Options.IOptionsMonitor<AssistantOptions> options,
        IAntiforgery antiforgery,
        bool validateCsrf)
    {
        var opts = options.CurrentValue;
        if (!opts.Enabled)
            return Error(404, "assistant_disabled", "The router assistant is disabled.");
        if (!IsAllowedHost(http, opts))
            return Error(421, "host_not_allowed", $"Host '{http.Request.Host.Host}' is not allowed for the assistant.");
        if (!IsAllowedOrigin(http))
            return Error(403, "origin_not_allowed", "Origin header does not match Host.");
        if (validateCsrf)
        {
            try
            {
                await antiforgery.ValidateRequestAsync(http);
            }
            catch (AntiforgeryValidationException)
            {
                return Error(400, "csrf_invalid", "Missing or invalid antiforgery token. Reload the page and try again.");
            }
        }
        return null;
    }

    private static bool IsAllowedOrigin(HttpContext http)
    {
        if (!http.Request.Headers.TryGetValue("Origin", out var origins) || origins.Count == 0)
            return true;
        for (var i = 0; i < origins.Count; i++)
        {
            var origin = origins[i];
            if (string.IsNullOrWhiteSpace(origin) || origin == "null") return false;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                return false;
            if (!string.Equals(uri.Host, http.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
                return false;
            var requestPort = http.Request.Host.Port ?? (http.Request.IsHttps ? 443 : 80);
            if (uri.Port != requestPort) return false;
        }
        return true;
    }

    private static bool IsAllowedHost(HttpContext http, AssistantOptions opts)
    {
        var host = http.Request.Host.Host;
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host == "127.0.0.1" || host == "::1" || host == "[::1]")
            return true;
        try
        {
            if (host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return true;
            if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
            {
                if (IPAddress.IsLoopback(ip)) return true;
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.Equals(ip)) return true;
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(opts.AllowedHosts))
            {
                foreach (var h in opts.AllowedHosts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (host.Equals(h, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch
        {
            // ignore enumeration errors
        }
        return false;
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > MaxBodyBytes)
            throw new AssistantRequestException(413, "body_too_large", "Request body is too large.");
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > MaxBodyBytes)
                throw new AssistantRequestException(413, "body_too_large", "Request body is too large.");
            ms.Write(buffer, 0, read);
        }
        if (ms.Length == 0) return default;
        var json = Encoding.UTF8.GetString(ms.ToArray());
        try
        {
            return JsonSerializer.Deserialize<T>(json, AssistantJson.Web);
        }
        catch (JsonException)
        {
            throw new AssistantRequestException(400, "invalid_json", "Request body is not valid JSON.");
        }
    }

    private static IResult Error(int statusCode, string code, string message) =>
        Results.Json(new { error = new { code, message } }, statusCode: statusCode);
}
