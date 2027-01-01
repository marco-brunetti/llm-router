using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.EntityFrameworkCore;

using LR.Application.Agents;
using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services.Development;

namespace LR.Application.Pages.Api;

/// <summary>
/// Authenticated dashboard-side control API under /api/development/v1. Requires local
/// administration or a project-scoped bridge credential; never accessible unauthenticated.
/// </summary>
public static class DevelopmentEndpoints
{
    private const int MaxBodyBytes = 64 * 1024;

    public static IEndpointRouteBuilder MapDevelopmentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/development/v1");

        group.MapGet("/status", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var settings = await svc.GetSettingsAsync(ct);
            return Results.Json(svc.GetStatus(settings));
        });

        group.MapGet("/settings", async (HttpContext http, DevelopmentService svc, AgentConnectionManager connections, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var (settings, selectors, effective) = await svc.GetSettingsResponseAsync(connections.IsAgentOnline, ct);
            return Results.Json(new JsonObject
            {
                ["workspaceCodes"] = OperatingSystem.IsLinux(),
                ["settings"] = settings,
                ["selectors"] = selectors,
                ["effectiveGlobalPolicy"] = effective
            });
        });

        group.MapPut("/settings", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.UpdateSettingsAsync(body, principal, ct));
        });

        group.MapPost("/settings/reset", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http) ?? new JsonObject();
            return Results.Json(await svc.ResetSettingsAsync(body, principal, ct));
        });

        group.MapGet("/projects/{projectId}/preferences", async (string projectId, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            if (!principal.CanAccessProject(projectId))
                return Error(403, "project_scope_denied", "bridge credential is not scoped to this project");
            return Results.Json(await svc.GetProjectPreferencesAsync(projectId, ct));
        });

        group.MapPut("/projects/{projectId}/preferences", async (string projectId, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.UpdateProjectPreferencesAsync(projectId, body, principal, ct));
        });

        group.MapPost("/projects/{projectId}/preferences/reset", async (string projectId, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http) ?? new JsonObject();
            return Results.Json(await svc.ResetProjectPreferencesAsync(projectId, body, principal, ct));
        });

        group.MapPost("/sessions", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.OpenSessionAsync(body, principal, ct));
        });

        group.MapGet("/sessions/{id:guid}", async (Guid id, HttpContext http, DevelopmentService svc, AgentConnectionManager connections, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.GetSessionAsync(id, principal, connections.IsAgentOnline, ct));
        });

        group.MapMethods("/sessions/{id:guid}", ["PATCH"], async (Guid id, HttpContext http, DevelopmentService svc, AgentConnectionManager connections, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.UpdateSessionAsync(id, body, principal, connections.IsAgentOnline, ct));
        });

        group.MapPost("/sessions/{id:guid}/{action}", async (Guid id, string action, HttpContext http, DevelopmentService svc, AgentConnectionManager connections, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http) ?? new JsonObject();
            return Results.Json(await svc.SessionActionAsync(id, action.ToLowerInvariant(), body, principal, connections.IsAgentOnline, ct));
        });

        group.MapPost("/tasks", async (HttpContext http, DevelopmentService svc, AgentConnectionManager connections, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            var idem = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
            return Results.Json(await svc.RegisterTaskAsync(body, idem, principal, connections.IsAgentOnline, ct));
        });

        group.MapGet("/tasks", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var q = http.Request.Query;
            var projectId = q["projectId"].FirstOrDefault();
            Guid? sessionId = Guid.TryParse(q["sessionId"].FirstOrDefault(), out var sid) ? sid : null;
            var state = q["state"].FirstOrDefault();
            var limit = int.TryParse(q["limit"].FirstOrDefault(), out var lim) ? lim : 50;
            return Results.Json(await svc.ListTasksAsync(projectId, sessionId, state, limit, principal, ct));
        });

        group.MapGet("/tasks/{id:guid}", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.GetTaskAsync(id, principal, ct));
        });

        group.MapPost("/telemetry/tools", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.RecordToolTelemetryAsync(body, principal, ct));
        });

        group.MapGet("/telemetry/tools", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var q = http.Request.Query;
            Guid? sid = Guid.TryParse(q["sessionId"].FirstOrDefault(), out var parsed) ? parsed : null;
            int limit = int.TryParse(q["limit"].FirstOrDefault(), out var lim) ? lim : 100;
            return Results.Json(await svc.ListToolTelemetryAsync(q["projectId"].FirstOrDefault(), sid, limit, principal, ct));
        });

        group.MapPost("/tasks/{id:guid}/events", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.PostEventsAsync(id, body, principal, ct));
        });

        group.MapPost("/tasks/{id:guid}/attempts", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.RecordAttemptAsync(id, body, principal, ct));
        });

        group.MapPost("/tasks/{id:guid}/apply-result", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.PostApplyResultAsync(id, body, principal, ct));
        });

        group.MapPost("/tasks/{id:guid}/{action}", async (Guid id, string action, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http) ?? new JsonObject();
            return Results.Json(await svc.ControlTaskAsync(id, action.ToLowerInvariant(), body, principal, ct));
        });

        group.MapPost("/leases/acquire", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.AcquireLeasesAsync(body, principal, ct));
        });

        group.MapPost("/leases/renew", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.RenewLeasesAsync(body, principal, ct));
        });

        group.MapPost("/leases/release", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.ReleaseLeasesAsync(body, principal, ct));
        });

        group.MapGet("/credentials", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.ListCredentialsAsync(http.Request.Query["projectId"].FirstOrDefault(), principal, ct));
        });

        group.MapPost("/credentials", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await ReadJsonObjectAsync(http);
            if (body is null) return BadRequest("invalid_json");
            return Results.Json(await svc.CreateCredentialAsync(body, principal, ct));
        });

        group.MapPost("/credentials/{id:guid}/revoke", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.RevokeCredentialAsync(id, principal, ct));
        });

        group.MapPost("/credentials/{id:guid}/rotate", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.RotateCredentialAsync(id, principal, ct));
        });

        return app;
    }

    public static async Task<DevelopmentPrincipal?> AuthAsync(HttpContext http, DevelopmentService svc, CancellationToken ct)
    {
        return await svc.AuthenticateAsync(http.Request.Headers.Authorization.FirstOrDefault(), ct);
    }

    private static IResult Unauthorized() => Error(401, "unauthorized", "valid local administration or bridge credential required");

    private static IResult BadRequest(string code) => Error(400, code, "request body must be a JSON object");

    public static IResult Error(int status, string code, string message, object? details = null)
    {
        var err = new JsonObject { ["code"] = code, ["message"] = message };
        if (details is not null)
            err["details"] = JsonSerializer.SerializeToNode(details, DevelopmentJson.Options);
        return Results.Json(new JsonObject { ["error"] = err }, statusCode: status);
    }

    public static async Task<JsonObject?> ReadJsonObjectAsync(HttpContext http)
    {
        if (http.Request.ContentLength is > MaxBodyBytes)
            throw new DevelopmentApiException(413, "payload_too_large", $"request body exceeds {MaxBodyBytes} bytes");
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0)
        {
            if (ms.Length + read > MaxBodyBytes)
                throw new DevelopmentApiException(413, "payload_too_large", $"request body exceeds {MaxBodyBytes} bytes");
            ms.Write(buffer, 0, read);
        }
        if (ms.Length == 0)
            return new JsonObject();
        try
        {
            var text = Encoding.UTF8.GetString(ms.ToArray());
            var node = JsonNode.Parse(text);
            return node as JsonObject ?? null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Local-only boundary for Guided Development: validates Host, Origin, and real remote address
/// before dashboard pages or control API run. Loopback by default; LAN administration requires
/// explicit AllowLanAdmin and still requires authentication/antiforgery.
/// </summary>
public static class DevelopmentBoundary
{
    public static IApplicationBuilder UseDevelopmentBoundary(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            var isApi = path.StartsWithSegments("/api/development");
            var isPage = path.StartsWithSegments("/Features/Development");
            if (!isApi && !isPage)
            {
                await next();
                return;
            }
            var db = context.RequestServices.GetRequiredService<LRDbContext>();
            var settings = await db.DevelopmentSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, context.RequestAborted)
                ?? new DevelopmentSettings();
            var reason = CheckBoundary(context, settings);
            if (reason is not null)
            {
                if (isApi)
                {
                    context.Response.StatusCode = reason.StartsWith("host") || reason.StartsWith("origin") ? 421 : 403;
                    context.Response.ContentType = "application/json";
                    var code = reason.Split(':')[0];
                    await context.Response.WriteAsJsonAsync(new
                    {
                        error = new { code, message = reason.Split(':', 2).ElementAtOrDefault(1) ?? code }
                    });
                }
                else
                {
                    context.Response.StatusCode = reason.StartsWith("host") || reason.StartsWith("origin") ? 421 : 403;
                    context.Response.ContentType = "text/plain; charset=utf-8";
                    await context.Response.WriteAsync("Guided Development is available from local administration only: " + (reason.Split(':', 2).ElementAtOrDefault(1) ?? reason));
                }
                return;
            }
            await next();
        });
    }

    public static string? CheckBoundary(HttpContext context, DevelopmentSettings settings)
    {
        var host = context.Request.Host.Host;
        if (string.IsNullOrWhiteSpace(host) || !IsAllowedHost(host, context))
            return $"host_not_allowed:Host '{host}' is not a local/configured host";
        if (context.Request.Headers.TryGetValue("Origin", out var origins) && origins.Count > 0)
        {
            for (var i = 0; i < origins.Count; i++)
            {
                var origin = origins[i];
                if (string.IsNullOrWhiteSpace(origin) || origin == "null")
                    return "origin_not_allowed:Origin header is not allowed";
                if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                    return "origin_not_allowed:Origin header is not allowed";
                if (!string.Equals(uri.Host, context.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
                    return "origin_not_allowed:Origin does not match Host";
                var reqPort = context.Request.Host.Port ?? (context.Request.IsHttps ? 443 : 80);
                var originPort = uri.Port;
                if (originPort != reqPort)
                    return "origin_not_allowed:Origin port does not match Host";
            }
        }
        var remote = context.Connection.RemoteIpAddress;
        if (remote is not null && !IPAddress.IsLoopback(remote) && !settings.AllowLanAdmin)
            return "local_admin_only:Guided Development administration is restricted to loopback use";
        return null;
    }

    private static bool IsAllowedHost(string host, HttpContext context)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host == "127.0.0.1" || host == "::1" || host == "[::1]")
            return true;
        // Allow the machine's own hostname and local interface addresses (not arbitrary proxy names).
        try
        {
            if (host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
            {
                if (IPAddress.IsLoopback(ip))
                    return true;
                foreach (var addr in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                             .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                             .Select(u => u.Address))
                {
                    if (addr.Equals(ip))
                        return true;
                }
            }
            var configured = context.RequestServices.GetService<IConfiguration>()?["Development:AllowedHosts"];
            if (!string.IsNullOrWhiteSpace(configured))
            {
                foreach (var h in configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (host.Equals(h, StringComparison.OrdinalIgnoreCase))
                        return true;
            }
        }
        catch
        {
            // ignore interface enumeration errors
        }
        return false;
    }
}
