using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using LR.Application.Pages.Api;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Models.OpenAI;
using LR.Core.Services;
using LR.Providers;

namespace LR.Core.Tests.Services;

public class PresetTaskClassifierTests
{
    private static IEngineCatalog Catalog() =>
        new ServiceCollection().AddBackendEngines()
            .BuildServiceProvider().GetRequiredService<IEngineCatalog>();

    private static ModelPreset ChatPreset() => new() { Name = "chat" };

    [Fact]
    public void EmbeddingPreset_IsClassifiedAndExcludedFromChat()
    {
        var preset = new ModelPreset
        {
            Name = "embed",
            Embeddings = true,
            Pooling = "last",
        };

        Assert.Equal("embedding", PresetTaskClassifier.TextTaskOf(preset));
        Assert.Equal("embedding", PresetTaskClassifier.TaskOf(preset, EngineModality.Text));
        Assert.True(PresetTaskClassifier.SupportsEmbeddings(preset, EngineModality.Text));
        Assert.False(PresetTaskClassifier.SupportsRerank(preset, EngineModality.Text));
        Assert.False(PresetTaskClassifier.IsChatPreset(preset, EngineModality.Text));
        Assert.Equal(["text"], PresetTaskClassifier.InputsOf(preset, EngineModality.Text));
        Assert.Equal(["embedding"], PresetTaskClassifier.OutputsOf(preset, EngineModality.Text));
    }

    [Fact]
    public void RerankPreset_WithRankPooling_SupportsRerankButNotEmbeddings()
    {
        var preset = new ModelPreset
        {
            Name = "rerank",
            Embeddings = true,
            Reranking = true,
            Pooling = "rank",
        };

        Assert.Equal("rerank", PresetTaskClassifier.TextTaskOf(preset));
        Assert.Equal("rerank", PresetTaskClassifier.TaskOf(preset, EngineModality.Text));
        Assert.True(PresetTaskClassifier.SupportsRerank(preset, EngineModality.Text));
        Assert.False(PresetTaskClassifier.SupportsEmbeddings(preset, EngineModality.Text));
        Assert.False(PresetTaskClassifier.IsChatPreset(preset, EngineModality.Text));
        Assert.Equal(["rerank"], PresetTaskClassifier.OutputsOf(preset, EngineModality.Text));
    }

    [Fact]
    public void RerankPreset_WithOnlyRerankingFlag_IsRerank()
    {
        var preset = new ModelPreset { Name = "rerank", Reranking = true };

        Assert.Equal("rerank", PresetTaskClassifier.TextTaskOf(preset));
        Assert.True(PresetTaskClassifier.SupportsRerank(preset, EngineModality.Text));
        Assert.False(PresetTaskClassifier.SupportsEmbeddings(preset, EngineModality.Text));
    }

    [Fact]
    public void ChatPreset_IsChatAndSupportsNoEmbeddingOrRerank()
    {
        var preset = ChatPreset();

        Assert.Equal("chat", PresetTaskClassifier.TextTaskOf(preset));
        Assert.Equal("chat", PresetTaskClassifier.TaskOf(preset, EngineModality.Text));
        Assert.False(PresetTaskClassifier.SupportsEmbeddings(preset, EngineModality.Text));
        Assert.False(PresetTaskClassifier.SupportsRerank(preset, EngineModality.Text));
        Assert.True(PresetTaskClassifier.IsChatPreset(preset, EngineModality.Text));
        Assert.Equal(["text"], PresetTaskClassifier.InputsOf(preset, EngineModality.Text));
        Assert.Equal(["text"], PresetTaskClassifier.OutputsOf(preset, EngineModality.Text));

        var vision = new ModelPreset { Name = "vision", Mmproj = "mmproj.gguf" };
        Assert.Equal(["text", "image"], PresetTaskClassifier.InputsOf(vision, EngineModality.Text));
    }

    [Fact]
    public void DecisionOnlyPreset_IsNotChat()
    {
        var preset = new ModelPreset { Name = "decision", GgufDecisionType = "laya" };

        Assert.Equal("decision", PresetTaskClassifier.TextTaskOf(preset));
        Assert.False(PresetTaskClassifier.IsChatPreset(preset, EngineModality.Text));
        Assert.Null(PresetTaskClassifier.ChatMismatchMessage("decision", [preset]));
    }

    [Fact]
    public void NonTextModalities_KeepTheirTasksAndDoNotSupportTextTasks()
    {
        var audio = new ModelPreset
        {
            Name = "tts",
            EngineSettings = new Dictionary<string, string> { ["audio.task"] = "tts" },
        };
        Assert.Equal("tts", PresetTaskClassifier.TaskOf(audio, EngineModality.Audio));
        Assert.Equal(["text"], PresetTaskClassifier.InputsOf(audio, EngineModality.Audio));
        Assert.Equal(["audio", "text", "artifact"], PresetTaskClassifier.OutputsOf(audio, EngineModality.Audio));
        Assert.False(PresetTaskClassifier.SupportsEmbeddings(audio, EngineModality.Audio));
        Assert.False(PresetTaskClassifier.SupportsRerank(audio, EngineModality.Audio));

        var image = new ModelPreset { Name = "image", Reranking = true };
        Assert.Equal("image", PresetTaskClassifier.TaskOf(image, EngineModality.Image));
        Assert.Equal(["text", "image"], PresetTaskClassifier.InputsOf(image, EngineModality.Image));
        Assert.Equal(["image", "video"], PresetTaskClassifier.OutputsOf(image, EngineModality.Image));
        Assert.False(PresetTaskClassifier.SupportsRerank(image, EngineModality.Image));
    }

    [Fact]
    public void ChatMismatchMessage_NamesEmbeddingAndRerankModels()
    {
        var embedding = new ModelPreset { Name = "embed", Embeddings = true };
        var rerank = new ModelPreset { Name = "rerank", Reranking = true };

        Assert.Equal("Model 'embed' is an embedding model and can't serve chat completions.",
            PresetTaskClassifier.ChatMismatchMessage("embed", [embedding]));
        Assert.Equal("Model 'rerank' is a rerank model and can't serve chat completions.",
            PresetTaskClassifier.ChatMismatchMessage("rerank", [rerank]));
        Assert.Null(PresetTaskClassifier.ChatMismatchMessage("chat", [ChatPreset()]));
        Assert.Null(PresetTaskClassifier.ChatMismatchMessage("pool", [embedding, ChatPreset()]));
        Assert.Null(PresetTaskClassifier.ChatMismatchMessage("unknown", []));
    }

    [Fact]
    public void ForChat_ExcludesEmbeddingRerankAndDecisionPresets()
    {
        var textServer = new ServerInstance { Id = Guid.NewGuid(), Name = "text", Engine = ServerEngine.LlamaCpp };
        var audioServer = new ServerInstance { Id = Guid.NewGuid(), Name = "audio", Engine = ServerEngine.AudioCpp };
        var chat = new ModelPreset { Name = "chat", ServerInstanceId = textServer.Id };
        var embedding = new ModelPreset { Name = "embed", ServerInstanceId = textServer.Id, Embeddings = true };
        var rerank = new ModelPreset { Name = "rerank", ServerInstanceId = textServer.Id, Reranking = true };
        var decision = new ModelPreset { Name = "decision", ServerInstanceId = textServer.Id, GgufDecisionType = "laya" };
        var audio = new ModelPreset { Name = "audio", ServerInstanceId = audioServer.Id };

        var result = new[] { chat, embedding, rerank, decision, audio }
            .ForChat([textServer, audioServer], Catalog())
            .Select(p => p.Name)
            .ToList();

        Assert.Equal(["chat"], result);
    }

    [Fact]
    public void CapabilityDto_SerializesSupportsFlags()
    {
        var dto = new ModelCapabilitiesInfo
        {
            Id = "rerank",
            Name = "rerank",
            Task = "rerank",
            SupportsRerank = true,
            SupportsEmbeddings = false,
            Inputs = ["text"],
            Outputs = ["rerank"],
        };

        var json = JsonSerializer.Serialize(dto);

        Assert.Contains("\"task\":\"rerank\"", json);
        Assert.Contains("\"supports_rerank\":true", json);
        Assert.Contains("\"supports_embeddings\":false", json);
        Assert.Contains("\"outputs\":[\"rerank\"]", json);

        var modelInfo = new ModelInfo { Id = "embed", Task = "embedding", SupportsEmbeddings = true };
        var modelJson = JsonSerializer.Serialize(modelInfo);
        Assert.Contains("\"task\":\"embedding\"", modelJson);
        Assert.Contains("\"supports_embeddings\":true", modelJson);
        Assert.Contains("\"supports_rerank\":false", modelJson);
    }
}
