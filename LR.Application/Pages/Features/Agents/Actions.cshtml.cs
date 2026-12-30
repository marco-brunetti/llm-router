using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

using LR.Application.Agents;
using LR.Core.Agents;
using LR.Core.Data;
using LR.Core.Models;

namespace LR.Application.Pages.Features.Agents;

/// <summary>JSON command endpoint behind the Agents pages (same shape as the Engines/Models action pages).</summary>
public class AgentActionsModel : PageModel
{
    private readonly LRDbContext _context;
    private readonly AgentConnectionManager _connections;
    private readonly AgentDeploymentService _deployment;
    private readonly AgentSettingsService _settings;

    public AgentActionsModel(LRDbContext context, AgentConnectionManager connections, AgentDeploymentService deployment, AgentSettingsService settings)
    {
        _context = context;
        _connections = connections;
        _deployment = deployment;
        _settings = settings;
    }

    [BindProperty] public string? Command { get; set; }
    [BindProperty] public Guid AgentId { get; set; }
    [BindProperty] public Guid TargetId { get; set; }
    [BindProperty] public Guid ClaimId { get; set; }
    [BindProperty] public Guid TakeoverId { get; set; }
    [BindProperty] public string? Value { get; set; }
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public string? HostOverride { get; set; }
    [BindProperty] public string? EngineRoot { get; set; }
    [BindProperty] public string? ModelRoot { get; set; }
    [BindProperty] public bool Flag { get; set; }
    [BindProperty] public ServerEngine Engine { get; set; } = ServerEngine.LlamaCpp;
    [BindProperty] public BackendType Backend { get; set; }
    [BindProperty] public string? ReleaseTag { get; set; }
    [BindProperty] public string? GitRef { get; set; }
    [BindProperty] public string? RepoId { get; set; }
    [BindProperty] public string? Filename { get; set; }
    [BindProperty] public string? Revision { get; set; }
    [BindProperty] public string? FilePath { get; set; }

    public async Task<IActionResult> OnPostAsync()
    {
        try
        {
            object result = Command?.ToLowerInvariant() switch
            {
                "savesettings" => await SaveSettingsAsync(),
                "setpublicurl" => await Ok(async () => await _settings.SetPublicUrlAsync(Value), "Router URL saved."),
                "setroutername" => await SetRouterNameAsync(),
                "regeneratetoken" => new { success = true, token = await _settings.RegenerateEnrollmentTokenAsync(), message = "New enrollment token generated. Agents already enrolled keep working." },
                "createhandoffcode" => await CreateHandoffCodeAsync(),
                "requestmove" => new { success = true, message = await RequestMoveAsync() },
                "approveclaim" => await DecideClaimAsync(approve: true),
                "rejectclaim" => await DecideClaimAsync(approve: false),
                "requesttakeover" => await RequestTakeoverAsync(force: false),
                "forcetakeover" => await RequestTakeoverAsync(force: true),
                "approvetakeover" => await DecideTakeoverAsync(approve: true),
                "rejecttakeover" => await DecideTakeoverAsync(approve: false),
                "setenabled" => await SetEnabledAsync(),
                "update" => await UpdateAgentAsync(),
                "restart" => await Ok(() => _connections.SendAsync(AgentId, new LR.Core.Agents.RestartAgentMessage()), "Restart requested."),
                "delete" => await DeleteAgentAsync(),
                "reconcile" => await Ok(() => _deployment.ReconcileFilesAsync(AgentId, restoreMissing: true, HttpContext.RequestAborted), "Checked the agent's files."),

                "installengine" => new { success = true, id = await _deployment.StartEngineInstallAsync(AgentId, Engine, Backend, Value, Name), message = "Install started." },
                "buildengine" => new { success = true, id = await _deployment.StartSourceBuildAsync(AgentId, TargetId, GitRef, Name), message = "Build started." },
                "updateengine" => new { success = true, id = await _deployment.StartEngineUpdateAsync(TargetId, string.IsNullOrWhiteSpace(Value) ? null : Value), message = "Update started." },
                "deleteengine" => new { success = await _deployment.DeleteBuildAsync(TargetId, Flag), message = "Build removed." },

                "downloadmodel" => await DownloadModelAsync(),
                "pullmodel" => new { success = true, id = await _deployment.StartModelPullAsync(AgentId, TargetId, Name), message = "Copy started." },
                "importmodel" => new { success = true, id = await _deployment.ImportModelAsync(AgentId, FilePath ?? "", Name), message = "Import started." },
                "refreshmodel" => await Ok(() => _deployment.RefreshModelAsync(TargetId), "Re-reading metadata on the agent."),
                "updatemodel" => new { success = true, id = await _deployment.StartModelUpdateAsync(TargetId), message = "Update started." },
                "deletemodel" => new { success = await _deployment.DeleteModelAsync(TargetId, Flag), message = "Model removed." },

                "canceljob" => new { success = await _deployment.CancelAsync(TargetId), message = "Cancelling…" },
                _ => new { success = false, message = $"Unknown command: {Command}" },
            };
            return new JsonResult(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new JsonResult(new { success = false, message = ex.Message });
        }
    }

    private static async Task<object> Ok(Func<Task> action, string message)
    {
        await action();
        return new { success = true, message };
    }

    private async Task<object> SaveSettingsAsync()
    {
        var agent = await _context.RemoteAgents.FindAsync(AgentId) ?? throw new InvalidOperationException("Agent not found.");
        if (!string.IsNullOrWhiteSpace(Name))
        {
            var name = Name.Trim();
            if (await _context.RemoteAgents.AnyAsync(a => a.Id != AgentId && a.Name == name))
                throw new InvalidOperationException($"Another agent is already called '{name}'.");
            agent.Name = name;
        }
        agent.HostOverride = string.IsNullOrWhiteSpace(HostOverride) ? null : HostOverride.Trim();
        agent.EngineRoot = string.IsNullOrWhiteSpace(EngineRoot) ? null : EngineRoot.Trim();
        agent.ModelRoot = string.IsNullOrWhiteSpace(ModelRoot) ? null : ModelRoot.Trim();
        agent.AutoUpdate = Flag;
        await _context.SaveChangesAsync();
        return new { success = true, message = "Agent settings saved." };
    }

    private async Task<object> SetEnabledAsync()
    {
        var agent = await _context.RemoteAgents.FindAsync(AgentId) ?? throw new InvalidOperationException("Agent not found.");
        if (!Flag)
        {
            var running = await _context.ServerInstances.CountAsync(s => s.AgentId == AgentId && (s.Status == ServerStatus.Running || s.Status == ServerStatus.Starting));
            if (running > 0)
                throw new InvalidOperationException($"Stop the {running} running server(s) on this agent before disabling it.");
        }
        agent.IsEnabled = Flag;
        await _context.SaveChangesAsync();
        if (!Flag)
            await _connections.DisconnectAsync(AgentId, "disabled");
        _connections.Log(AgentId, "info", Flag ? "Enabled." : "Disabled.");
        return new { success = true, message = Flag ? "Agent enabled." : "Agent disabled." };
    }

    private async Task<object> UpdateAgentAsync()
    {
        var version = await _connections.RequestUpdateAsync(AgentId, force: Flag);
        return new { success = true, message = version is null ? "The agent already runs the router's version." : $"Updating the agent to {version}…" };
    }

    private async Task<object> DeleteAgentAsync()
    {
        var agent = await _context.RemoteAgents.FindAsync(AgentId) ?? throw new InvalidOperationException("Agent not found.");
        var servers = await _context.ServerInstances.CountAsync(s => s.AgentId == AgentId);
        if (servers > 0)
            throw new InvalidOperationException($"Delete the {servers} server(s) on this agent first.");

        // The agent's engine/model rows cascade with it; presets pointing at those models just lose the link.
        _context.RemoteAgents.Remove(agent);
        await _context.SaveChangesAsync();
        await _connections.DisconnectAsync(AgentId, "deleted");
        return new { success = true, message = $"Agent '{agent.Name}' deleted. Uninstall the agent on that machine to stop it reconnecting." };
    }

    private async Task<object> DownloadModelAsync()
    {
        if (string.IsNullOrWhiteSpace(RepoId) || string.IsNullOrWhiteSpace(Filename))
            throw new InvalidOperationException("Repo and file name are required.");
        var id = await _deployment.StartModelDownloadAsync(AgentId, RepoId, Filename, Revision, Name);
        return new { success = true, id, message = "Download started." };
    }
    private async Task<object> CreateHandoffCodeAsync()
    {
        var agent = await _context.RemoteAgents.FindAsync(AgentId)
            ?? throw new InvalidOperationException("Agent not found.");
        var settings = await _settings.GetAsync();
        var now = DateTime.UtcNow;
        var routerUrl = AgentSettingsService.ResolveRouterUrl(settings, Request);
        var routerName = AgentSettingsService.ResolveRouterName(settings);
        var secret = AgentSecrets.Generate("lrhs_");
        var code = AgentHandoffCodec.Encode(routerUrl, routerName, secret);
        _context.AgentHandoffCodes.Add(new AgentHandoffCode
        {
            CodeHash = AgentSecrets.Hash(code),
            PreferredAgentId = agent.Id,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(15),
        });
        // Drop expired/old rows so the tables stay tiny.
        var staleCodes = await _context.AgentHandoffCodes.Where(c => c.ExpiresAt < now.AddHours(-1)).ToListAsync();
        if (staleCodes.Count > 0) _context.AgentHandoffCodes.RemoveRange(staleCodes);
        var staleClaims = await _context.PendingAgentClaims.Where(c => c.ExpiresAt < now.AddHours(-1)).ToListAsync();
        if (staleClaims.Count > 0) _context.PendingAgentClaims.RemoveRange(staleClaims);
        await _context.SaveChangesAsync();
        return new
        {
            success = true,
            code,
            routerUrl,
            routerName,
            expiresAt = now.AddMinutes(15),
            message = "Handoff code created. Paste it into Move to another router on the main currently connected to the node.",
        };
    }

    private async Task<string> RequestMoveAsync()
    {
        if (string.IsNullOrWhiteSpace(Value))
            throw new InvalidOperationException("Paste a handoff code generated by the receiving router.");
        var settings = await _settings.GetAsync();
        await _connections.RequestHandoffAsync(AgentId, Value.Trim(),
            AgentSettingsService.ResolveRouterName(settings), HttpContext.RequestAborted);
        return "Move requested — approve it in the receiving router's dashboard.";
    }

    private async Task<object> DecideClaimAsync(bool approve)
    {
        var claim = await _context.PendingAgentClaims.FindAsync(ClaimId)
            ?? throw new InvalidOperationException("Pending node claim not found.");
        if (claim.Status != PendingAgentClaimStatus.Pending)
            throw new InvalidOperationException($"This request is already {claim.Status.ToString().ToLowerInvariant()}.");
        if (claim.ExpiresAt <= DateTime.UtcNow)
        {
            claim.Status = PendingAgentClaimStatus.Expired;
            await _context.SaveChangesAsync();
            throw new InvalidOperationException("This request has expired. Start the move again for a fresh prompt.");
        }
        claim.Status = approve ? PendingAgentClaimStatus.Approved : PendingAgentClaimStatus.Rejected;
        claim.DecidedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return new
        {
            success = true,
            message = approve ? "Approved. The node will disconnect from the other main cleanly and connect here." : "Request declined; the node stays connected to the other main.",
        };
    }

    private async Task<object> SetRouterNameAsync()
    {
        await _settings.SetRouterDisplayNameAsync(Value);
        var name = AgentSettingsService.ResolveRouterName(await _settings.GetAsync());
        await _connections.NotifyRouterNameAsync(name, HttpContext.RequestAborted);
        return new { success = true, message = "Router name saved." };
    }

    private async Task<object> RequestTakeoverAsync(bool force = false)
    {
        var agent = await _context.RemoteAgents.FindAsync(AgentId)
            ?? throw new InvalidOperationException("Node not found.");
        if (_connections.IsAgentOnline(agent.Id))
            throw new InvalidOperationException("This node is already connected to this router.");
        if (agent.HandoffCompletedAt is null || string.IsNullOrWhiteSpace(agent.HandoffTargetUrl))
            throw new InvalidOperationException("This node is not on standby on another main.");
        if (!Uri.TryCreate(agent.HandoffTargetUrl, UriKind.Absolute, out var targetUri)
            || (targetUri.Scheme != Uri.UriSchemeHttp && targetUri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("The current owner's address is invalid.");
        if (force && (agent.DirectPort is not > 0 || string.IsNullOrWhiteSpace(agent.DirectToken)))
            throw new InvalidOperationException(
                "This node has no saved direct endpoint token on this main yet. It must connect to this main once before it can be force-reclaimed.");
        var settings = await _settings.GetAsync();
        var requesterUrl = AgentSettingsService.ResolveRouterUrl(settings, Request);
        var requesterName = AgentSettingsService.ResolveRouterName(settings);
        var code = AgentHandoffCodec.Encode(requesterUrl, requesterName, AgentSecrets.Generate("lrhs_"));
        var now = DateTime.UtcNow;
        var handoff = new AgentHandoffCode
        {
            CodeHash = AgentSecrets.Hash(code),
            PreferredAgentId = agent.Id,
            AutoApprove = true,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(2),
        };
        _context.AgentHandoffCodes.Add(handoff);
        await _context.SaveChangesAsync(HttpContext.RequestAborted);
        string? ownerError = null;
        if (!force)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
                var requestUri = new Uri(new Uri(agent.HandoffTargetUrl.TrimEnd('/') + "/"),
                    AgentProtocol.TakeoverRequestPath.TrimStart('/'));
                using var response = await http.PostAsJsonAsync(requestUri, new AgentTakeoverRequest
                {
                    AgentId = agent.Id,
                    RequesterName = requesterName,
                    RequesterUrl = requesterUrl,
                    HandoffCode = code,
                }, AgentProtocol.JsonOptions, HttpContext.RequestAborted);
                var text = await response.Content.ReadAsStringAsync(HttpContext.RequestAborted);
                AgentTakeoverRequestResponse? result = null;
                try { result = JsonSerializer.Deserialize<AgentTakeoverRequestResponse>(text, AgentProtocol.JsonOptions); }
                catch (JsonException) { }
                if (!response.IsSuccessStatusCode || result?.Success != true)
                    throw new InvalidOperationException(result?.Message ?? $"The current owner returned HTTP {(int)response.StatusCode}.");
                return new
                {
                    success = true,
                    mode = "owner",
                    targetName = string.IsNullOrWhiteSpace(result.OwnerName) ? agent.HandoffTargetName : result.OwnerName,
                    targetUrl = agent.HandoffTargetUrl.TrimEnd('/'),
                    expiresAt = result.ExpiresAt,
                    message = $"Request sent to {result.OwnerName ?? agent.HandoffTargetName}. Approve the disconnect there; the node will reconnect here automatically.",
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                ownerError = ex.Message;
            }
        }

        // The current main is unreachable (or could not accept the prompt), or the operator chose
        // to force a reclaim: ask the node directly through its authenticated LAN listener. The
        // node still has to complete the auto-approved claim against this receiving router.
        string? directError = null;
        try
        {
            var directOk = await TryDirectTakeoverAsync(agent, code, HttpContext.RequestAborted);
            if (directOk)
            {
                _connections.Log(agent.Id, "warning", force
                    ? $"Force reclaim sent directly to {agent.Name}; skipped {agent.HandoffTargetName}."
                    : $"Direct takeover sent to {agent.Name}; {agent.HandoffTargetName} could not be reached.");
                return new
                {
                    success = true,
                    mode = "direct",
                    targetName = agent.HandoffTargetName,
                    targetUrl = agent.HandoffTargetUrl.TrimEnd('/'),
                    expiresAt = handoff.ExpiresAt,
                    message = force
                        ? $"Force reclaim sent directly to the node; skipped {agent.HandoffTargetName}. It will reconnect here automatically."
                        : $"Could not reach {agent.HandoffTargetName} ({ownerError}); sent a direct handoff request to the node. It will reconnect here automatically.",
                };
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            directError = ex.Message;
        }

        _context.AgentHandoffCodes.Remove(handoff);
        await _context.SaveChangesAsync(CancellationToken.None);
        throw new InvalidOperationException(force
            ? $"Could not reach the node directly ({directError ?? "direct endpoint unavailable"}). " +
              "The node needs to have connected to this main once so its direct endpoint token is known."
            : $"Could not reach {agent.HandoffTargetName} ({ownerError}) or the node directly ({directError ?? "direct endpoint unavailable"}). " +
              "The node needs to have connected to this main once so its direct endpoint token is known.");
    }

    private static async Task<bool> TryDirectTakeoverAsync(RemoteAgent agent, string handoffCode, CancellationToken ct)
    {
        if (agent.DirectPort is not > 0 || string.IsNullOrWhiteSpace(agent.DirectToken))
            throw new InvalidOperationException("this node has no direct endpoint registered yet");
        var hosts = DirectTakeoverAddresses.Build(agent, Environment.MachineName);
        if (hosts.Count == 0)
            throw new InvalidOperationException("node address is unknown");

        var failures = new List<string>();
        foreach (var host in hosts)
        {
            ct.ThrowIfCancellationRequested();
            var formattedHost = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
            Uri uri;
            try
            {
                uri = new Uri($"http://{formattedHost}:{agent.DirectPort}/agent/direct/handoff");
            }
            catch (UriFormatException)
            {
                failures.Add($"{host}: invalid address");
                continue;
            }

            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                using var request = new HttpRequestMessage(HttpMethod.Post, uri);
                request.Headers.TryAddWithoutValidation(AgentProtocol.DirectTokenHeader, agent.DirectToken);
                // StringContent computes Content-Length; the agent's minimal LAN listener does not parse chunked bodies.
                var requestBody = JsonSerializer.Serialize(new AgentDirectHandoffRequest { HandoffCode = handoffCode },
                    AgentProtocol.JsonOptions);
                request.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request, ct);
                var status = (int)response.StatusCode;
                if (status is 200 or 202)
                    return true;
                var body = await response.Content.ReadAsStringAsync(ct);
                if (status is 401 or 403)
                    throw new InvalidOperationException($"direct endpoint at {host} rejected the stored token (HTTP {status}).");
                var detail = string.IsNullOrWhiteSpace(body) ? string.Empty : $" {Truncate(body, 160)}";
                failures.Add($"{host}: HTTP {status}{detail}");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                failures.Add($"{host}: {ex.Message}");
            }
        }

        throw new InvalidOperationException($"direct endpoint unreachable or refused ({string.Join("; ", failures)})");
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    private async Task<object> DecideTakeoverAsync(bool approve)
    {
        var request = await _context.PendingAgentTakeovers.FindAsync(TakeoverId)
            ?? throw new InvalidOperationException("Takeover request not found.");
        if (request.Status != PendingAgentTakeoverStatus.Pending)
            throw new InvalidOperationException($"This request is already {request.Status.ToString().ToLowerInvariant()}.");
        if (request.ExpiresAt <= DateTime.UtcNow)
        {
            request.Status = PendingAgentTakeoverStatus.Expired;
            request.DecidedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            throw new InvalidOperationException("This request has expired.");
        }
        if (!approve)
        {
            request.Status = PendingAgentTakeoverStatus.Rejected;
            request.DecidedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            return new { success = true, message = $"Kept the node on this main. {request.RequesterName} was not given access." };
        }

        var settings = await _settings.GetAsync();
        await _connections.RequestHandoffAsync(request.AgentId, request.HandoffCode,
            AgentSettingsService.ResolveRouterName(settings), HttpContext.RequestAborted);
        request.Status = PendingAgentTakeoverStatus.Approved;
        request.DecidedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return new
        {
            success = true,
            message = $"Disconnecting the node from this main and moving it to {request.RequesterName}.",
        };
    }

}
