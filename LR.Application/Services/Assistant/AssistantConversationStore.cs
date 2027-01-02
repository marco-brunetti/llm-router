using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace LR.Application.Services.Assistant;

public sealed class AssistantConversation
{
    public string Id { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public List<AssistantMessage> Messages { get; } = new();
    public string ModelSource { get; set; } = "local";
    public Guid? PresetId { get; set; }
    public string? ModelName { get; set; }
    public string Mode { get; set; } = "read";
    public string? OpenCodeSessionId { get; set; }
    public string? OpenCodeProvider { get; set; }
    public string? OpenCodeModel { get; set; }
    public string? PagePath { get; set; }
    public bool ColdStartConfirmed { get; set; }
}

public sealed class AssistantPendingAction
{
    public string Id { get; init; } = string.Empty;
    public string ConversationId { get; init; } = string.Empty;
    public string ToolName { get; init; } = string.Empty;
    public string ToolCallId { get; init; } = string.Empty;
    public string ArgsJson { get; init; } = "{}";
    public string ArgsHash { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string? Details { get; init; }
    public string? TargetType { get; init; }
    public string? TargetName { get; init; }
    public string ModelSource { get; init; } = "local";
    public string? ModelName { get; init; }
    public Guid? PresetId { get; init; }
    public string? PagePath { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; init; } = DateTimeOffset.UtcNow.AddSeconds(120);
}

public sealed class AssistantConversationStore
{
    private readonly ConcurrentDictionary<string, AssistantConversation> _conversations = new(StringComparer.Ordinal);

    public AssistantConversation? TryGet(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        Prune();
        return _conversations.TryGetValue(id.Trim(), out var conv) ? conv : null;
    }

    public AssistantConversation Create(string modelSource)
    {
        Prune();
        var conv = new AssistantConversation
        {
            Id = "ac_" + Guid.NewGuid().ToString("N"),
            ModelSource = modelSource,
        };
        _conversations[conv.Id] = conv;
        return conv;
    }

    public bool Remove(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        return _conversations.TryRemove(id.Trim(), out _);
    }

    public void Prune()
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-4);
        foreach (var kv in _conversations)
        {
            if (kv.Value.UpdatedAt < cutoff && kv.Value.Gate.CurrentCount == 1)
                _conversations.TryRemove(kv.Key, out _);
        }
        if (_conversations.Count <= 200) return;
        foreach (var old in _conversations.Values.OrderBy(c => c.UpdatedAt).Take(_conversations.Count - 200))
        {
            if (old.Gate.CurrentCount == 1)
                _conversations.TryRemove(old.Id, out _);
        }
    }
}

public sealed class AssistantActionStore
{
    private readonly ConcurrentDictionary<string, AssistantPendingAction> _actions = new(StringComparer.Ordinal);

    public void Add(AssistantPendingAction action)
    {
        Prune();
        _actions[action.Id] = action;
    }

    public AssistantPendingAction? TryGet(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        Prune();
        return _actions.TryGetValue(id.Trim(), out var action) ? action : null;
    }

    public AssistantPendingAction? Take(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        _actions.TryRemove(id.Trim(), out var action);
        return action;
    }

    public bool HasPendingForConversation(string conversationId) =>
        _actions.Values.Any(a => a.ConversationId == conversationId && a.ExpiresAt > DateTimeOffset.UtcNow);

    public void RemoveForConversation(string conversationId)
    {
        foreach (var kv in _actions.Where(kv => kv.Value.ConversationId == conversationId))
            _actions.TryRemove(kv.Key, out _);
    }

    public void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _actions)
        {
            if (kv.Value.ExpiresAt <= now)
                _actions.TryRemove(kv.Key, out _);
        }
    }

    public static string HashArgs(string argsJson)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(argsJson ?? "{}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
