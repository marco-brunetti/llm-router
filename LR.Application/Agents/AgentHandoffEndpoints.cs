using Microsoft.EntityFrameworkCore;

using LR.Core.Agents;
using LR.Core.Data;
using LR.Core.Models;

namespace LR.Application.Agents;

/// <summary>
/// Node ownership claim/approval endpoints and the fallback HTTP detach notice used when a node
/// changes routers while its old WebSocket is down.
/// </summary>
public static class AgentHandoffEndpoints
{
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(2);

    public static void MapAgentHandoffEndpoints(this WebApplication app)
    {
        app.MapPost(AgentProtocol.ClaimStartPath, StartClaimAsync);
        app.MapGet(AgentProtocol.ClaimBasePath + "/{id:guid}", PollClaimAsync);
        app.MapPost(AgentProtocol.ClaimBasePath + "/{id:guid}/complete", CompleteClaimAsync);
        app.MapPost(AgentProtocol.DetachNoticePath, DetachNoticeAsync);
        app.MapPost(AgentProtocol.TakeoverRequestPath, RequestTakeoverAsync);
    }

    private static string StateName(PendingAgentClaimStatus status) => status switch
    {
        PendingAgentClaimStatus.Pending => "busy",
        PendingAgentClaimStatus.Approved => "approved",
        PendingAgentClaimStatus.Rejected => "rejected",
        PendingAgentClaimStatus.Expired => "expired",
        PendingAgentClaimStatus.Completed => "completed",
        _ => "unknown",
    };

    private static async Task<RemoteAgent?> FindTargetAgentAsync(
        LRDbContext context, Guid? preferredAgentId, string? machineId, CancellationToken ct)
    {
        RemoteAgent? agent = null;
        if (preferredAgentId is { } preferred)
            agent = await context.RemoteAgents.FirstOrDefaultAsync(a => a.Id == preferred, ct);
        if (agent is null && !string.IsNullOrWhiteSpace(machineId))
            agent = await context.RemoteAgents.FirstOrDefaultAsync(a => a.MachineId == machineId, ct);
        return agent;
    }

    private static async Task<IResult> StartClaimAsync(
        AgentClaimStartRequest body, AgentSettingsService settings, LRDbContext context, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var current = await settings.GetAsync(ct);
        Guid? preferredAgentId = body.PreferredAgentId;
        AgentHandoffCode? code = null;

        if (!string.IsNullOrWhiteSpace(body.HandoffCode))
        {
            var hash = AgentSecrets.Hash(body.HandoffCode.Trim());
            code = await context.AgentHandoffCodes.FirstOrDefaultAsync(c => c.CodeHash == hash, ct);
            if (code is null || code.UsedAt is not null || code.ExpiresAt <= now)
            {
                return Results.Json(new AgentClaimStartResponse
                {
                    State = "rejected",
                    RouterName = AgentSettingsService.ResolveRouterName(current),
                    ExpiresAt = now,
                    Message = "The handoff code is invalid, expired, or already used. Generate a fresh code on the receiving router.",
                });
            }
            preferredAgentId = code.PreferredAgentId;
            code.UsedAt = now;
        }
        else if (!AgentSecrets.Matches(body.EnrollmentToken, current.EnrollmentToken))
        {
            return Results.Json(new AgentClaimStartResponse
            {
                State = "rejected",
                RouterName = AgentSettingsService.ResolveRouterName(current),
                ExpiresAt = now,
                Message = "The enrollment token was rejected.",
            });
        }

        var target = await FindTargetAgentAsync(context, preferredAgentId, body.MachineId, ct);
        if (target is not null && !target.IsEnabled)
        {
            return Results.Json(new AgentClaimStartResponse
            {
                State = "rejected",
                RouterName = AgentSettingsService.ResolveRouterName(current),
                ExpiresAt = now,
                Message = $"Node '{target.Name}' is disabled on this router. Enable it before moving it here.",
            });
        }

        var currentRouter = string.IsNullOrWhiteSpace(body.CurrentRouter?.Url) ? null : body.CurrentRouter;
        var autoApprove = code?.AutoApprove == true;
        var busy = currentRouter is not null && !autoApprove;
        var claim = new PendingAgentClaim
        {
            Id = Guid.NewGuid(),
            PollTokenHash = string.Empty,
            PreferredAgentId = target?.Id ?? preferredAgentId,
            MachineId = body.MachineId,
            Hostname = body.Hostname,
            Rid = body.Rid,
            CurrentRouterName = currentRouter?.Name,
            CurrentRouterUrl = currentRouter?.Url,
            CurrentConnectionActive = body.CurrentConnectionActive,
            WorkloadJson = body.Workload is null ? null : System.Text.Json.JsonSerializer.Serialize(body.Workload, AgentProtocol.JsonOptions),
            Status = busy ? PendingAgentClaimStatus.Pending : PendingAgentClaimStatus.Approved,
            CreatedAt = now,
            ExpiresAt = now + ClaimLifetime,
            DecidedAt = busy ? null : now,
        };
        var pollToken = AgentSecrets.Generate("lrc_");
        claim.PollTokenHash = AgentSecrets.Hash(pollToken);
        context.PendingAgentClaims.Add(claim);
        await context.SaveChangesAsync(ct);

        return Results.Json(new AgentClaimStartResponse
        {
            ClaimId = claim.Id,
            PollToken = pollToken,
            State = StateName(claim.Status),
            RouterName = AgentSettingsService.ResolveRouterName(current),
            CurrentRouter = busy ? currentRouter : null,
            ExpiresAt = claim.ExpiresAt,
            Message = busy
                ? $"Node is busy on {currentRouter!.Name ?? currentRouter.Url}."
                : null,
        });
    }

    private static bool TokenMatches(PendingAgentClaim claim, string? token) =>
        !string.IsNullOrEmpty(token) && AgentSecrets.Matches(AgentSecrets.Hash(token), claim.PollTokenHash);

    private static async Task<IResult> PollClaimAsync(
        Guid id, string? token, LRDbContext context, CancellationToken ct)
    {
        var claim = await context.PendingAgentClaims.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (claim is null || !TokenMatches(claim, token))
            return Results.Unauthorized();
        if (claim.Status is PendingAgentClaimStatus.Pending && claim.ExpiresAt <= DateTime.UtcNow)
            claim.Status = PendingAgentClaimStatus.Expired;
        if (claim.Status is PendingAgentClaimStatus.Approved or PendingAgentClaimStatus.Completed && claim.ExpiresAt <= DateTime.UtcNow)
            claim.Status = PendingAgentClaimStatus.Expired;
        await context.SaveChangesAsync(ct);
        return Results.Json(new AgentClaimPollResponse
        {
            State = StateName(claim.Status),
            ExpiresAt = claim.ExpiresAt,
            Message = claim.Status == PendingAgentClaimStatus.Pending
                ? "Waiting for approval in the receiving router's dashboard."
                : claim.Status == PendingAgentClaimStatus.Expired ? "The request expired." : null,
        });
    }

    private static async Task<IResult> CompleteClaimAsync(
        Guid id, string? token, LRDbContext context, CancellationToken ct)
    {
        var claim = await context.PendingAgentClaims.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (claim is null || !TokenMatches(claim, token))
            return Results.Unauthorized();
        var now = DateTime.UtcNow;
        if (claim.Status == PendingAgentClaimStatus.Pending && claim.ExpiresAt <= now)
            claim.Status = PendingAgentClaimStatus.Expired;
        if (claim.Status == PendingAgentClaimStatus.Approved && claim.ExpiresAt <= now)
            claim.Status = PendingAgentClaimStatus.Expired;
        if (claim.Status != PendingAgentClaimStatus.Approved)
        {
            await context.SaveChangesAsync(ct);
            return Results.Conflict(new { error = StateName(claim.Status) });
        }

        var agent = await FindTargetAgentAsync(context, claim.PreferredAgentId, claim.MachineId, ct);
        if (agent is null)
        {
            var name = string.IsNullOrWhiteSpace(claim.Hostname) ? "agent" : claim.Hostname.Trim();
            agent = new RemoteAgent
            {
                Id = claim.PreferredAgentId ?? Guid.NewGuid(),
                Name = name,
            };
            context.RemoteAgents.Add(agent);
        }
        if (!agent.IsEnabled)
            return Results.Conflict(new { error = $"Node '{agent.Name}' is disabled on this router." });

        var secret = AgentSecrets.Generate("lra_");
        agent.SecretHash = AgentSecrets.Hash(secret);
        agent.MachineId = string.IsNullOrWhiteSpace(claim.MachineId) ? agent.MachineId : claim.MachineId;
        agent.Hostname = claim.Hostname ?? agent.Hostname;
        agent.Rid = claim.Rid ?? agent.Rid;
        agent.LastError = null;
        agent.HandoffTargetName = null;
        agent.HandoffTargetUrl = null;
        agent.HandoffStartedAt = null;
        agent.HandoffCompletedAt = null;
        agent.HandoffSummary = null;
        agent.HandoffNote = null;
        claim.Status = PendingAgentClaimStatus.Completed;
        claim.DecidedAt = now;
        await context.SaveChangesAsync(ct);

        return Results.Json(new AgentEnrollResponse
        {
            AgentId = agent.Id,
            Secret = secret,
            Name = agent.Name,
        });
    }

    private static async Task<IResult> RequestTakeoverAsync(
        AgentTakeoverRequest body, LRDbContext context, AgentSettingsService settings,
        AgentConnectionManager connections, CancellationToken ct)
    {
        if (body.AgentId == Guid.Empty || string.IsNullOrWhiteSpace(body.HandoffCode)
            || string.IsNullOrWhiteSpace(body.RequesterUrl) || string.IsNullOrWhiteSpace(body.RequesterName))
            return Results.BadRequest(new AgentTakeoverRequestResponse { Success = false, Message = "Incomplete takeover request." });

        var payload = AgentHandoffCodec.TryDecode(body.HandoffCode);
        if (payload is null
            || !string.Equals(payload.Url.TrimEnd('/'), body.RequesterUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new AgentTakeoverRequestResponse { Success = false, Message = "The handoff code does not match the requesting router." });

        var agent = await context.RemoteAgents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == body.AgentId, ct);
        if (agent is null)
            return Results.NotFound(new AgentTakeoverRequestResponse { Success = false, Message = "Node not found." });
        if (connections.GetConnection(agent.Id) is null || !connections.IsAgentOnline(agent.Id))
            return Results.Conflict(new AgentTakeoverRequestResponse
            {
                Success = false,
                OwnerName = AgentSettingsService.ResolveRouterName(await settings.GetAsync(ct)),
                Message = $"Node '{agent.Name}' is not connected to this router right now.",
            });

        var now = DateTime.UtcNow;
        var stale = await context.PendingAgentTakeovers
            .Where(t => t.AgentId == agent.Id && t.Status == PendingAgentTakeoverStatus.Pending)
            .ToListAsync(ct);
        foreach (var old in stale)
        {
            old.Status = PendingAgentTakeoverStatus.Expired;
            old.DecidedAt = now;
        }
        var takeover = new PendingAgentTakeover
        {
            Id = Guid.NewGuid(),
            AgentId = agent.Id,
            RequesterName = body.RequesterName.Trim(),
            RequesterUrl = body.RequesterUrl.TrimEnd('/'),
            HandoffCode = body.HandoffCode.Trim(),
            Status = PendingAgentTakeoverStatus.Pending,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(2),
        };
        context.PendingAgentTakeovers.Add(takeover);
        await context.SaveChangesAsync(ct);

        return Results.Json(new AgentTakeoverRequestResponse
        {
            Success = true,
            RequestId = takeover.Id,
            ExpiresAt = takeover.ExpiresAt,
            OwnerName = AgentSettingsService.ResolveRouterName(await settings.GetAsync(ct)),
            Message = $"{takeover.RequesterName} requested this node. Confirm the disconnect on this router's Nodes page.",
        });
    }

    private static async Task<IResult> DetachNoticeAsync(
        AgentDetachNoticeRequest body, HttpRequest http, LRDbContext context, AgentConnectionManager connections, CancellationToken ct)
    {
        var agent = await AuthenticateAgentAsync(http, context);
        if (agent is null) return Results.Unauthorized();
        await connections.ApplyDetachNoticeAsync(agent.Id, body, ct);
        return Results.Ok();
    }

    private static async Task<RemoteAgent?> AuthenticateAgentAsync(HttpRequest request, LRDbContext context)
    {
        if (!Guid.TryParse(request.Headers[AgentProtocol.AgentIdHeader], out var agentId)) return null;
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var token = header["Bearer ".Length..].Trim();
        if (string.IsNullOrEmpty(token)) return null;
        var agent = await context.RemoteAgents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId);
        return agent is not null && AgentSecrets.Matches(AgentSecrets.Hash(token), agent.SecretHash) ? agent : null;
    }
}
