using System.Text.Json;
using System.Text.Json.Serialization;

namespace LR.Application.Services.Assistant;

public sealed class AssistantChatRequest
{
    [JsonPropertyName("conversationId")]
    public string? ConversationId { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("model")]
    public AssistantModelSelection? Model { get; set; }

    /// <summary>"read" or "write".</summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>Current dashboard path + query string (used only for page context).</summary>
    [JsonPropertyName("pagePath")]
    public string? PagePath { get; set; }

    /// <summary>Explicit user confirmation before selecting a stopped/different local preset.</summary>
    [JsonPropertyName("allowColdStart")]
    public bool AllowColdStart { get; set; }
}

public sealed class AssistantModelSelection
{
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("presetId")]
    public Guid? PresetId { get; set; }

    [JsonPropertyName("presetName")]
    public string? PresetName { get; set; }

    /// <summary>OpenCode providerID (e.g. "opencode-go") when source is "opencode".</summary>
    [JsonPropertyName("openCodeProvider")]
    public string? OpenCodeProvider { get; set; }

    /// <summary>OpenCode model id when source is "opencode".</summary>
    [JsonPropertyName("openCodeModel")]
    public string? OpenCodeModel { get; set; }
}

public sealed class AssistantApproveRequest
{
    [JsonPropertyName("conversationId")]
    public string? ConversationId { get; set; }

    [JsonPropertyName("actionId")]
    public string? ActionId { get; set; }

    [JsonPropertyName("approve")]
    public bool Approve { get; set; }

    [JsonPropertyName("mode")]
    public string? Mode { get; set; }
}

public sealed class AssistantResetRequest
{
    [JsonPropertyName("conversationId")]
    public string? ConversationId { get; set; }
}

public sealed class AssistantUnlockRequest
{
    [JsonPropertyName("token")]
    public string? Token { get; set; }
}

public sealed class AssistantMessage
{
    public string Role { get; set; } = string.Empty;
    public string? Content { get; set; }
    public List<AssistantToolCall>? ToolCalls { get; set; }
    public string? ToolCallId { get; set; }
    public string? Name { get; set; }
}

public sealed class AssistantToolCall
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Arguments { get; set; } = "{}";
}

public sealed class AssistantModelTurn
{
    public string Content { get; set; } = string.Empty;
    public List<AssistantToolCall> ToolCalls { get; set; } = new();
    public string? FinishReason { get; set; }
}

public sealed class AssistantRequestException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public AssistantRequestException(int statusCode, string code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

public sealed class AssistantModelException : Exception
{
    public AssistantModelException(string message) : base(message) { }
}

public static class AssistantJson
{
    public static readonly JsonSerializerOptions Web = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
