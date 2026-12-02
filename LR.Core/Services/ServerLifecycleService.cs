using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Enable/disable lifecycle for server instances. Disabling is orthogonal to process status:
/// a disabled server may still be running until it drains or is stopped explicitly.
/// </summary>
public sealed class ServerLifecycleService
{
    public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(120);

    private readonly LRDbContext _context;
    private readonly IServerManager _serverManager;
    private readonly IServerConcurrencyLimiter _limiter;
    private readonly IServerLogService _logs;

    public ServerLifecycleService(
        LRDbContext context,
        IServerManager serverManager,
        IServerConcurrencyLimiter limiter,
        IServerLogService logs)
    {
        _context = context;
        _serverManager = serverManager;
        _limiter = limiter;
        _logs = logs;
    }

    public async Task<ServerInstance> SetEnabledAsync(
        Guid serverId, bool enabled, bool stop, string? reason, CancellationToken cancellationToken = default)
    {
        var server = await _context.ServerInstances.FindAsync([serverId], cancellationToken)
            ?? throw new KeyNotFoundException($"Server instance {serverId} not found.");

        if (enabled)
        {
            server.IsEnabled = true;
            server.DisabledReason = null;
            server.DisabledAtUtc = null;
            server.PendingStop = false;
            server.DrainDeadlineUtc = null;
            await _context.SaveChangesAsync(cancellationToken);
            await _logs.LogAsync(server, ServerLogLevel.Info, "Server enabled for inference.");
            return server;
        }

        server.IsEnabled = false;
        server.DisabledReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        server.DisabledAtUtc = DateTime.UtcNow;
        server.PendingStop = stop;
        server.DrainDeadlineUtc = stop ? DateTime.UtcNow.Add(DefaultDrainTimeout) : null;

        if (stop && _limiter.InFlight(server.Id) == 0
            && server.Status is ServerStatus.Running or ServerStatus.Error)
        {
            await _logs.LogAsync(server, ServerLogLevel.Info,
                $"Disabling and stopping server{(string.IsNullOrWhiteSpace(reason) ? "" : $" — {reason.Trim()}")}.");
            await _context.SaveChangesAsync(cancellationToken);
            try
            {
                await _serverManager.StopAsync(server.Id);
                server.PendingStop = false;
                server.DrainDeadlineUtc = null;
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                await _logs.LogAsync(server, ServerLogLevel.Warning,
                    $"Could not stop disabled server immediately: {ex.Message}");
            }
            return server;
        }

        await _context.SaveChangesAsync(cancellationToken);
        await _logs.LogAsync(server, ServerLogLevel.Info,
            stop
                ? $"Server disabled; waiting for {_limiter.InFlight(server.Id)} in-flight request(s) before stopping."
                : "Server disabled for new inference (still running).");
        return server;
    }

    /// <summary>Stops a disabled server once its in-flight work is done or the drain deadline passed.</summary>
    public async Task<bool> StopIfDrainedAsync(Guid serverId, CancellationToken cancellationToken = default)
    {
        var server = await _context.ServerInstances.FindAsync([serverId], cancellationToken);
        if (server is null || server.IsEnabled || !server.PendingStop)
            return false;

        bool drained = _limiter.InFlight(server.Id) == 0;
        bool expired = server.DrainDeadlineUtc is { } deadline && DateTime.UtcNow >= deadline;
        if (!drained && !expired)
            return false;

        // A start that was already in flight is allowed to settle; the next tick stops it.
        if (server.Status is ServerStatus.Starting or ServerStatus.Reconnecting or ServerStatus.Stopping)
            return false;

        if (server.Status is ServerStatus.Running or ServerStatus.Error)
        {
            await _logs.LogAsync(server, ServerLogLevel.Info,
                expired && !drained
                    ? "Drain timeout reached; force-stopping disabled server."
                    : "Disabled server is idle; stopping it.");
            await _serverManager.StopAsync(server.Id);
        }

        server.PendingStop = false;
        server.DrainDeadlineUtc = null;
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }
}
