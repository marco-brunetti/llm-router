using LR.Core.Models;
using LR.Core.Services.EngineBuilds;

namespace LR.Core.Services;

/// <summary>
/// Derives a preset's serving task and task-specific capabilities from its existing engine
/// fields (<see cref="ModelPreset.Embeddings"/>, <see cref="ModelPreset.Reranking"/>, pooling)
/// and the modality of the engine that hosts it. No extra persisted columns are needed.
/// </summary>
public static class PresetTaskClassifier
{
    public const string Chat = "chat";
    public const string Embedding = "embedding";
    public const string Rerank = "rerank";
    public const string Decision = "decision";
    public const string Image = "image";

    /// <summary>
    /// True when the preset's llama.cpp server is started with <c>--embeddings</c> and pooling
    /// actually produces vectors. Rank pooling only serves reranking, not embeddings.
    /// </summary>
    public static bool SupportsEmbeddings(ModelPreset preset, EngineModality modality) =>
        modality == EngineModality.Text
        && preset.Embeddings == true
        && !string.Equals(preset.Pooling, "rank", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the preset asks llama.cpp to enable the rerank endpoint (<c>--reranking</c>).</summary>
    public static bool SupportsRerank(ModelPreset preset, EngineModality modality) =>
        modality == EngineModality.Text && preset.Reranking == true;

    /// <summary>
    /// True for embedding and reranking presets — the text-engine presets that cannot answer
    /// chat/completions. Used to keep them out of chat-only listings and behind clear errors.
    /// </summary>
    public static bool IsEmbeddingOrRerank(ModelPreset preset) =>
        preset.Embeddings == true || preset.Reranking == true;

    /// <summary>
    /// The task of a text-engine preset: rerank when <see cref="ModelPreset.Reranking"/> is
    /// enabled, embedding when <see cref="ModelPreset.Embeddings"/> is enabled, decision for a
    /// native decision-only model, otherwise chat.
    /// </summary>
    public static string TextTaskOf(ModelPreset preset)
    {
        if (preset.Reranking == true)
            return Rerank;
        if (preset.Embeddings == true)
            return Embedding;
        if (ModelKindClassifier.IsDecisionOnly(preset.GgufDecisionType))
            return Decision;
        return Chat;
    }

    /// <summary>
    /// The preset's task: its audio.cpp task for audio engines, <c>image</c> for image engines,
    /// otherwise the text task (chat/embedding/rerank/decision).
    /// </summary>
    public static string? TaskOf(ModelPreset preset, EngineModality modality) => modality switch
    {
        EngineModality.Audio => AudioPresetSettings.TaskOf(preset),
        EngineModality.Image => Image,
        _ => TextTaskOf(preset),
    };

    /// <summary>
    /// True when the preset can answer chat/completions: a text-engine preset that is not an
    /// embedding/rerank model and not a decision-only model.
    /// </summary>
    public static bool IsChatPreset(ModelPreset preset, EngineModality modality) =>
        modality == EngineModality.Text
        && !IsEmbeddingOrRerank(preset)
        && !ModelKindClassifier.IsDecisionOnly(preset.GgufDecisionType);

    /// <summary>
    /// If every preset matching a requested model name is an embedding/rerank preset, returns a
    /// clear 400-worthy message for chat handlers; otherwise null.
    /// </summary>
    public static string? ChatMismatchMessage(string? model, IReadOnlyCollection<ModelPreset> presets)
    {
        if (presets.Count == 0 || presets.Any(p => !IsEmbeddingOrRerank(p)))
            return null;

        var task = TextTaskOf(presets.First());
        var article = task == Rerank ? "a" : "an";
        return $"Model '{model}' is {article} {task} model and can't serve chat completions.";
    }

    /// <summary>Declared input kinds for the preset (mirrors the capabilities endpoint).</summary>
    public static IReadOnlyList<string> InputsOf(ModelPreset preset, EngineModality modality, bool? vision = null)
    {
        switch (modality)
        {
            case EngineModality.Audio:
            {
                var audioTask = AudioPresetSettings.TaskOf(preset);
                return AudioPresetSettings.KindOfTask(audioTask) switch
                {
                    AudioTaskKind.Speech => audioTask == "clon" ? ["text", "audio"] : ["text"],
                    AudioTaskKind.Music => ["text"],
                    AudioTaskKind.Transcription => ["audio"],
                    _ => ["audio", "text"],
                };
            }
            case EngineModality.Image:
                return ["text", "image"];
            default:
            {
                var hasVision = vision ?? (!string.IsNullOrEmpty(preset.Mmproj) || !string.IsNullOrEmpty(preset.MmprojUrl));
                return hasVision ? ["text", "image"] : ["text"];
            }
        }
    }

    /// <summary>Declared output kinds for the preset (mirrors the capabilities endpoint).</summary>
    public static IReadOnlyList<string> OutputsOf(ModelPreset preset, EngineModality modality)
    {
        switch (modality)
        {
            case EngineModality.Audio:
            {
                var audioTask = AudioPresetSettings.TaskOf(preset);
                return AudioPresetSettings.KindOfTask(audioTask) == AudioTaskKind.Transcription
                    ? ["text"]
                    : ["audio", "text", "artifact"];
            }
            case EngineModality.Image:
                return ["image", "video"];
            default:
                return TextTaskOf(preset) switch
                {
                    Rerank => ["rerank"],
                    Embedding => ["embedding"],
                    _ => ["text"],
                };
        }
    }
}
