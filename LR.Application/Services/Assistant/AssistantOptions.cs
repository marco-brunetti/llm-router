namespace LR.Application.Services.Assistant;

/// <summary>
/// Configuration for the in-page router assistant. Bound from the "Assistant" section.
/// Secrets are intentionally referenced by environment variable or mode-600 file rather than
/// committed appsettings values.
/// </summary>
public sealed class AssistantOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Allows the "Read + write" mode at all (still requires admin auth when configured).</summary>
    public bool AllowReadWrite { get; set; } = true;

    /// <summary>Require the local admin token cookie before write mode / write tools are allowed.</summary>
    public bool RequireAdminForWrite { get; set; } = true;

    /// <summary>Blank derives http://127.0.0.1:&lt;routing or admin port&gt;.</summary>
    public string LocalGatewayBaseUrl { get; set; } = string.Empty;

    /// <summary>Optional API key for loopback gateway calls when Gateway:RequireApiKey is enabled.</summary>
    public string LocalGatewayApiKey { get; set; } = string.Empty;

    public string OpenCodeBaseUrl { get; set; } = "http://127.0.0.1:49374";

    /// <summary>OpenCode v2 service.json (contains the local API password). ~ is expanded.</summary>
    public string OpenCodeServiceFile { get; set; } = "~/.config/opencode/service.json";

    /// <summary>Optional direct password override (env LR_ASSISTANT_OPENCODE_PASSWORD also works).</summary>
    public string OpenCodePassword { get; set; } = string.Empty;

    public string OpenCodeAgent { get; set; } = "plan";

    /// <summary>Optional "providerID/modelID" override; blank uses OpenCode's default model.</summary>
    public string OpenCodeModel { get; set; } = string.Empty;

    public int MaxInputChars { get; set; } = 8000;
    public int MaxToolCallsPerTurn { get; set; } = 8;
    public int MaxToolResultChars { get; set; } = 6000;
    public int MaxHistoryMessages { get; set; } = 40;
    public int MaxContextChars { get; set; } = 14000;
    public int TurnTimeoutSeconds { get; set; } = 600;
    public int ApprovalExpirySeconds { get; set; } = 120;

    /// <summary>Extra comma-separated allowed Host header values (besides loopback/local interfaces).</summary>
    public string AllowedHosts { get; set; } = string.Empty;

    /// <summary>
    /// Optional comma-separated preset names marked tool-capable in the model picker. Empty =
    /// all chat-capable local presets are offered (tool failures still fail safe server-side).
    /// </summary>
    public string ToolCapableModels { get; set; } = string.Empty;

    /// <summary>
    /// Optional semicolon-separated read-only source roots for search_source/read_source_file/
    /// find_source_files. Blank auto-detects the nested llm-router repo (LR.slnx) and its parent
    /// ai-balancer repo (when AGENTS.md + scripts exist). Entries may be "label=path".
    /// </summary>
    public string SourceRoots { get; set; } = string.Empty;
}
