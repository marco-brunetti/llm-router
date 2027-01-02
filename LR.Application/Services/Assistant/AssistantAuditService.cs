using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using LR.Core.Data;
using LR.Core.Models;

namespace LR.Application.Services.Assistant;

/// <summary>Persists assistant write-audit records without ever failing the request path.</summary>
public sealed class AssistantAuditService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AssistantAuditService> _logger;

    public AssistantAuditService(IServiceScopeFactory scopeFactory, ILogger<AssistantAuditService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task RecordAsync(
        string conversationId,
        string modelSource,
        string? modelName,
        string mode,
        string toolName,
        string? targetType,
        string? targetName,
        string? argsHash,
        string? summary,
        string outcome,
        string? error = null,
        int? durationMs = null,
        string? remoteIp = null,
        CancellationToken ct = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
            db.AssistantAuditEvents.Add(new AssistantAuditEvent
            {
                ConversationId = Truncate(conversationId, 64),
                ModelSource = Truncate(modelSource, 32),
                ModelName = Truncate(modelName, 256),
                Mode = Truncate(mode, 16),
                ToolName = Truncate(toolName, 64),
                TargetType = Truncate(targetType, 32),
                TargetName = Truncate(targetName, 256),
                ArgsHash = Truncate(argsHash, 64),
                Summary = Truncate(summary, 1024),
                Outcome = Truncate(outcome, 32),
                Error = Truncate(error, 512),
                DurationMs = durationMs,
                RemoteIp = Truncate(remoteIp, 64),
                Timestamp = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write assistant audit event for tool {Tool} ({Outcome})", toolName, outcome);
        }
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value.Length <= max ? value : value[..max];
    }
}
