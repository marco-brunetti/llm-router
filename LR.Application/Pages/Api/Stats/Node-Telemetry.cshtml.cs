using System.Globalization;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

using LR.Application.Agents;
using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Application.Pages.Api.Stats;

/// <summary>
/// <c>GET /api/stats/node-telemetry</c>: telemetry history and latest snapshot for every remote
/// node, optionally filtered to one agent.
/// <list type="bullet">
/// <item><c>from</c>, <c>to</c> — ISO timestamps; default the last 24 hours. Ranges are clamped to 31 days.</item>
/// <item><c>agentId</c> — optional agent id to return a single node.</item>
/// </list>
/// Returns points bucketed into at most 360 samples per node.
/// </summary>
public class NodeTelemetryModel : PageModel
{
    private const int MaxPoints = 360;
    private static readonly TimeSpan MaxRange = TimeSpan.FromDays(31);
    private static readonly TimeSpan DefaultRange = TimeSpan.FromHours(24);

    private readonly LRDbContext _context;
    private readonly INodeTelemetryService _telemetry;
    private readonly AgentConnectionManager _connections;

    public NodeTelemetryModel(
        LRDbContext context,
        INodeTelemetryService telemetry,
        AgentConnectionManager connections)
    {
        _context = context;
        _telemetry = telemetry;
        _connections = connections;
    }

    [BindProperty(SupportsGet = true)] public string? From { get; set; }
    [BindProperty(SupportsGet = true)] public string? To { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? AgentId { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        var now = DateTimeOffset.UtcNow;

        var to = TryParseIso(To) ?? now;
        var from = TryParseIso(From) ?? now - DefaultRange;
        if (from >= to)
        {
            to = now;
            from = now - DefaultRange;
        }
        if (to - from > MaxRange)
            from = to - MaxRange;

        var rangeSeconds = (to - from).TotalSeconds;
        var bucketSeconds = Math.Max(1, (int)Math.Ceiling(rangeSeconds / MaxPoints));

        var query = _context.RemoteAgents.AsNoTracking();
        if (AgentId is { } agentId)
            query = query.Where(a => a.Id == agentId);
        var agents = await query.OrderBy(a => a.Name).ToListAsync(ct);

        var nodes = new List<object>(agents.Count);
        foreach (var agent in agents)
        {
            var latest = await _telemetry.GetLatestAsync(agent.Id, ct);
            var points = await _telemetry.GetSeriesAsync(agent.Id, from, to, MaxPoints, ct);

            nodes.Add(new
            {
                agentId = agent.Id,
                name = agent.Name,
                online = _connections.IsAgentOnline(agent.Id),
                lastSeenAt = FormatTimestamp(agent.LastSeenAt),
                latest = latest is null ? null : ToPointJson(latest),
                points = points.Select(ToPointJson).ToList(),
            });
        }

        return new JsonResult(new
        {
            from = from.ToString("O", CultureInfo.InvariantCulture),
            to = to.ToString("O", CultureInfo.InvariantCulture),
            bucketSeconds,
            nodes,
        });
    }

    private static DateTimeOffset? TryParseIso(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string? FormatTimestamp(DateTime? value)
    {
        if (value is not { } dt) return null;
        var utc = dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
        };
        return utc.ToString("O", CultureInfo.InvariantCulture);
    }

    private static object ToPointJson(NodeTelemetryPoint p) => new
    {
        timestamp = p.Timestamp.ToString("O", CultureInfo.InvariantCulture),
        cpuPercent = p.CpuPercent,
        cpuTemperatureC = p.CpuTemperatureC,
        memoryUsedBytes = p.MemoryUsedBytes,
        memoryTotalBytes = p.MemoryTotalBytes,
        gpuCount = p.GpuCount,
        gpuName = p.GpuName,
        gpuUtilizationPercent = p.GpuUtilizationPercent,
        gpuTemperatureC = p.GpuTemperatureC,
        gpuMemoryUsedBytes = p.GpuMemoryUsedBytes,
        gpuMemoryTotalBytes = p.GpuMemoryTotalBytes,
        gpuMemoryFreeBytes = p.GpuMemoryFreeBytes,
        gpuPowerWatts = p.GpuPowerWatts,
        gpuPowerLimitWatts = p.GpuPowerLimitWatts,
        gpuSmClockMhz = p.GpuSmClockMhz,
        gpuMemClockMhz = p.GpuMemClockMhz,
        gpuPstate = p.GpuPstate,
        gpuThrottleReasons = string.IsNullOrWhiteSpace(p.GpuThrottleReasons)
            ? Array.Empty<string>()
            : p.GpuThrottleReasons.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        cpuPackageWatts = p.CpuPackageWatts,
    };
}
