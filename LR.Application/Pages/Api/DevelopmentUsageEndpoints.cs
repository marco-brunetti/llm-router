using System.Text.Json.Nodes;

using LR.Core.Services.Development;

namespace LR.Application.Pages.Api;

/// <summary>
/// Phase 1.5 Guided Development usage, teacher entry/import, baselines, savings, rates and
/// exports. All routes require local administration or a project-scoped bridge credential.
/// </summary>
public static class DevelopmentUsageEndpoints
{
    public static IEndpointRouteBuilder MapDevelopmentUsageEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/development/v1");

        group.MapGet("/usage/summary", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var q = http.Request.Query;
            return Results.Json(await svc.GetUsageSummaryAsync(
                q["projectId"].FirstOrDefault(), q["range"].FirstOrDefault(), q["from"].FirstOrDefault(), q["to"].FirstOrDefault(),
                q["client"].FirstOrDefault(), q["teacher"].FirstOrDefault(), q["worker"].FirstOrDefault(),
                q["quality"].FirstOrDefault(), q["outcome"].FirstOrDefault(),
                ParseBool(q["includeSynthetic"].FirstOrDefault()), principal, ct));
        });

        group.MapGet("/usage/records", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var q = http.Request.Query;
            return Results.Json(await svc.ListUsageRecordsAsync(
                q["projectId"].FirstOrDefault(), q["sessionId"].FirstOrDefault(), q["taskId"].FirstOrDefault(),
                q["range"].FirstOrDefault(), q["from"].FirstOrDefault(), q["to"].FirstOrDefault(),
                q["client"].FirstOrDefault(), q["teacher"].FirstOrDefault(), q["worker"].FirstOrDefault(),
                q["quality"].FirstOrDefault(), q["outcome"].FirstOrDefault(),
                ParseInt(q["limit"].FirstOrDefault(), 100), ParseInt(q["offset"].FirstOrDefault(), 0),
                ParseBool(q["includeSynthetic"].FirstOrDefault()), principal, ct));
        });

        group.MapGet("/usage/export", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var q = http.Request.Query;
            var (contentType, content, fileName) = await svc.BuildUsageExportAsync(
                q["projectId"].FirstOrDefault(), q["range"].FirstOrDefault(), q["from"].FirstOrDefault(), q["to"].FirstOrDefault(),
                q["client"].FirstOrDefault(), q["teacher"].FirstOrDefault(), q["worker"].FirstOrDefault(),
                q["quality"].FirstOrDefault(), q["outcome"].FirstOrDefault(),
                q["format"].FirstOrDefault() ?? "json", principal, ct);
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
            return Results.Text(content, contentType);
        });

        group.MapPost("/usage/backfill", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http) ?? new JsonObject();
            return Results.Json(await svc.BackfillUsageAsync(body, principal, ct));
        });

        group.MapPost("/usage/cleanup", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http) ?? new JsonObject();
            return Results.Json(await svc.CleanupUsageAsync(body, principal, ct));
        });

        group.MapGet("/usage/sessions", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var q = http.Request.Query;
            return Results.Json(await svc.ListUsageSessionsAsync(
                q["projectId"].FirstOrDefault(), q["range"].FirstOrDefault(), q["from"].FirstOrDefault(), q["to"].FirstOrDefault(),
                q["client"].FirstOrDefault(), q["teacher"].FirstOrDefault(), q["worker"].FirstOrDefault(),
                q["quality"].FirstOrDefault(), q["outcome"].FirstOrDefault(),
                ParseInt(q["limit"].FirstOrDefault(), 50), ParseInt(q["offset"].FirstOrDefault(), 0), principal, ct));
        });

        group.MapGet("/usage/drilldown", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var q = http.Request.Query;
            if (!Guid.TryParse(q["sessionId"].FirstOrDefault(), out var sessionId))
                return DevelopmentEndpoints.Error(400, "session_required", "sessionId query parameter must be a UUID");
            return Results.Json(await svc.GetUsageDrilldownAsync(q["projectId"].FirstOrDefault(), sessionId, principal, ct));
        });

        group.MapDelete("/usage/records/{id:guid}", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.DeleteUsageRecordAsync(id, principal, ct));
        });

        group.MapDelete("/usage/projects/{projectId}", async (string projectId, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.DeleteProjectUsageAsync(projectId, principal, ct));
        });

        // ---- teacher usage (manual entry / validated import / corrections) ----
        group.MapGet("/teacher-usage", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var q = http.Request.Query;
            Guid? sid = Guid.TryParse(q["sessionId"].FirstOrDefault(), out var parsed) ? parsed : null;
            return Results.Json(await svc.ListTeacherUsageAsync(
                q["projectId"].FirstOrDefault(), sid,
                ParseInt(q["limit"].FirstOrDefault(), 100), ParseInt(q["offset"].FirstOrDefault(), 0), principal, ct));
        });

        group.MapPost("/teacher-usage", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http);
            if (body is null) return DevelopmentEndpoints.Error(400, "invalid_json", "request body must be a JSON object");
            return Results.Json(await svc.AddTeacherUsageAsync(body, principal, ct));
        });

        group.MapPost("/teacher-usage/import", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http);
            if (body is null) return DevelopmentEndpoints.Error(400, "invalid_json", "request body must be a JSON object");
            return Results.Json(await svc.ImportTeacherUsageAsync(body, principal, ct));
        });

        group.MapPost("/teacher-usage/{id:guid}/correct", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http);
            if (body is null) return DevelopmentEndpoints.Error(400, "invalid_json", "request body must be a JSON object");
            return Results.Json(await svc.CorrectTeacherUsageAsync(id, body, principal, ct));
        });

        group.MapDelete("/teacher-usage/{id:guid}", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.DeleteTeacherUsageAsync(id, principal, ct));
        });

        // ---- codex teacher telemetry (project-scoped bridge credential) ----
        group.MapPost("/telemetry/teacher", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http);
            if (body is null) return DevelopmentEndpoints.Error(400, "invalid_json", "request body must be a JSON object");
            return Results.Json(await svc.AddCodexTeacherUsageAsync(body, principal, ct));
        });

        // ---- baselines ----
        group.MapGet("/baselines", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.ListBaselinesAsync(http.Request.Query["projectId"].FirstOrDefault(), principal, ct));
        });

        group.MapPost("/baselines", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http);
            if (body is null) return DevelopmentEndpoints.Error(400, "invalid_json", "request body must be a JSON object");
            return Results.Json(await svc.CreateBaselineAsync(body, principal, ct));
        });

        group.MapDelete("/baselines/{id:guid}", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.DeleteBaselineAsync(id, principal, ct));
        });

        // ---- savings / comparisons ----
        group.MapPost("/savings/compare", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http);
            if (body is null) return DevelopmentEndpoints.Error(400, "invalid_json", "request body must be a JSON object");
            return Results.Json(await svc.CompareSavingsAsync(body, principal, ct));
        });

        group.MapGet("/savings/summary", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var q = http.Request.Query;
            return Results.Json(await svc.GetSavingsSummaryAsync(
                q["projectId"].FirstOrDefault(), q["range"].FirstOrDefault(), q["from"].FirstOrDefault(), q["to"].FirstOrDefault(),
                q["client"].FirstOrDefault(), q["teacher"].FirstOrDefault(), q["worker"].FirstOrDefault(),
                q["quality"].FirstOrDefault(), q["outcome"].FirstOrDefault(),
                ParseBool(q["includeSynthetic"].FirstOrDefault()), principal, ct));
        });

        // ---- optional operator-supplied rates ----
        group.MapGet("/rates", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.ListRatesAsync(principal, ct));
        });

        group.MapPost("/rates", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http);
            if (body is null) return DevelopmentEndpoints.Error(400, "invalid_json", "request body must be a JSON object");
            return Results.Json(await svc.AddRateAsync(body, principal, ct));
        });

        group.MapDelete("/rates/{id:guid}", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return Unauthorized();
            return Results.Json(await svc.DeleteRateAsync(id, principal, ct));
        });

        return app;
    }

    private static IResult Unauthorized() => DevelopmentEndpoints.Error(401, "unauthorized", "valid administration or bridge credential required");

    private static bool ParseBool(string? value) =>
        value is not null && (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1");

    private static int ParseInt(string? value, int fallback) => int.TryParse(value, out var n) ? n : fallback;
}
