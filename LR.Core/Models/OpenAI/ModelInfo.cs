using System.Text.Json.Serialization;

namespace LR.Core.Models.OpenAI;

/// <summary>
/// Model info returned by the /v1/models endpoint.
/// </summary>
public class ModelInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("object")]
    public string Object { get; set; } = "model";

    [JsonPropertyName("created")]
    public long Created { get; set; }

    [JsonPropertyName("owned_by")]
    public string OwnedBy { get; set; } = "local";

    /// <summary>
    /// Serving task (chat/embedding/rerank/decision/image/audio task). Extra field beyond the
    /// OpenAI model shape; lets clients filter embedding/rerank models out of chat pickers.
    /// </summary>
    [JsonPropertyName("task")]
    public string? Task { get; set; }

    [JsonPropertyName("supports_embeddings")]
    public bool SupportsEmbeddings { get; set; }

    [JsonPropertyName("supports_rerank")]
    public bool SupportsRerank { get; set; }
}
