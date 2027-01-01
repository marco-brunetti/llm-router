using System.Text.Json.Nodes;

using LR.Core.Services.Development;

namespace LR.Application.Pages.Api;

/// <summary>Phase 1.5 external target metadata and consent audit endpoints.</summary>
public static class DevelopmentTargetEndpoints
{
    public static IEndpointRouteBuilder MapDevelopmentTargetEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/development/v1");
        group.MapGet("/external-targets", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return DevelopmentEndpoints.Error(401, "unauthorized", "valid administration or bridge credential required");
            return Results.Json(await svc.ListExternalTargetsAsync(principal, ct));
        });
        group.MapPost("/external-targets", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return DevelopmentEndpoints.Error(401, "unauthorized", "valid administration credential required");
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http);
            if (body is null) return DevelopmentEndpoints.Error(400, "invalid_json", "request body must be a JSON object");
            return Results.Json(await svc.RegisterExternalTargetAsync(body, principal, ct));
        });
        group.MapPost("/external-targets/{alias}/enable", async (string alias, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return DevelopmentEndpoints.Error(401, "unauthorized", "valid administration credential required");
            return Results.Json(await svc.SetExternalTargetEnabledAsync(alias, true, principal, ct));
        });
        group.MapPost("/external-targets/{alias}/disable", async (string alias, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return DevelopmentEndpoints.Error(401, "unauthorized", "valid administration credential required");
            return Results.Json(await svc.SetExternalTargetEnabledAsync(alias, false, principal, ct));
        });
        group.MapPost("/external-targets/{alias}/remove", async (string alias, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return DevelopmentEndpoints.Error(401, "unauthorized", "valid administration credential required");
            return Results.Json(await svc.RemoveExternalTargetAsync(alias, principal, ct));
        });

        group.MapPost("/external-consents", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return DevelopmentEndpoints.Error(401, "unauthorized", "valid administration credential required");
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http);
            if (body is null) return DevelopmentEndpoints.Error(400, "invalid_json", "request body must be a JSON object");
            return Results.Json(await svc.RegisterExternalConsentAsync(body, principal, ct));
        });
        group.MapGet("/external-consents", async (HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return DevelopmentEndpoints.Error(401, "unauthorized", "valid administration or bridge credential required");
            return Results.Json(await svc.ListExternalConsentsAsync(http.Request.Query["projectId"].FirstOrDefault(), principal, ct));
        });
        group.MapGet("/external-consents/{id:guid}", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return DevelopmentEndpoints.Error(401, "unauthorized", "valid administration or bridge credential required");
            return Results.Json(await svc.GetExternalConsentAsync(id, principal, ct));
        });
        group.MapPost("/external-consents/{id:guid}/revoke", async (Guid id, HttpContext http, DevelopmentService svc, CancellationToken ct) =>
        {
            var principal = await DevelopmentEndpoints.AuthAsync(http, svc, ct);
            if (principal is null) return DevelopmentEndpoints.Error(401, "unauthorized", "valid administration credential required");
            var body = await DevelopmentEndpoints.ReadJsonObjectAsync(http) ?? new JsonObject();
            return Results.Json(await svc.RevokeExternalConsentAsync(id, body, principal, ct));
        });
        return app;
    }
}
