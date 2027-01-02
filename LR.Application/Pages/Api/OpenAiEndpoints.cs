using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace LR.Application.Pages.Api;

/// <summary>
/// Extension methods for registering OpenAI-compatible API endpoints.
/// </summary>
public static class OpenAiEndpoints
{
    /// <summary>
    /// Maps OpenAI-compatible endpoints:
    /// - POST /v1/chat/completions
    /// - POST /v1/embeddings
    /// - POST /v1/rerank
    /// - POST /v1/images/generations
    /// - GET  /v1/realtime (WebSocket)
    /// - POST /v1/systemone (decision models)
    /// - GET  /v1/models[?task=...]
    /// - GET  /v1/models/capabilities
    /// </summary>
    public static IEndpointRouteBuilder MapOpenAiEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("").AddEndpointFilter<ApiKeyAuthFilter>();

        group.MapPost("/v1/chat/completions", async (
                OpenAiHandler handler,
                HttpRequest httpRequest,
                HttpResponse httpResponse,
                CancellationToken ct) =>
            {
                return await handler.HandleChatCompletionAsync(httpRequest, httpResponse, ct);
            });

        group.MapPost("/v1/embeddings", async (
                OpenAiHandler handler,
                HttpRequest httpRequest,
                CancellationToken ct) =>
            {
                return await handler.HandleEmbeddingsAsync(httpRequest, ct);
            });

        group.MapPost(RerankGateway.Path, async (
                OpenAiHandler handler,
                HttpRequest httpRequest,
                CancellationToken ct) =>
            {
                return await handler.HandleRerankAsync(httpRequest, ct);
            });

        group.MapPost(ImagesGateway.GenerationsPath, async (
                ImagesGateway images,
                HttpRequest httpRequest,
                CancellationToken ct) =>
            {
                return await images.HandleGenerationsAsync(httpRequest, ct);
            });

        group.MapPost(SystemOneGateway.Path, async (
                SystemOneGateway systemOne,
                HttpRequest httpRequest,
                CancellationToken ct) =>
            {
                return await systemOne.HandleAsync(httpRequest, ct);
            });

        group.MapPost(AudioGateway.SpeechPath, async (
                AudioGateway audio,
                HttpRequest httpRequest,
                CancellationToken ct) =>
                await audio.HandleSpeechAsync(httpRequest, ct));

        group.MapPost(AudioGateway.TranscriptionsPath, async (
                AudioGateway audio,
                HttpRequest httpRequest,
                CancellationToken ct) =>
                await audio.HandleTranscriptionAsync(httpRequest, ct));

        group.MapPost(AudioGateway.TranscriptionsDetailsPath, async (
                AudioGateway audio,
                HttpRequest httpRequest,
                CancellationToken ct) =>
                await audio.HandleTranscriptionDetailsAsync(httpRequest, ct));

        group.MapPost(AudioGateway.TasksRunPath, async (
                AudioGateway audio,
                HttpRequest httpRequest,
                CancellationToken ct) =>
                await audio.HandleTasksRunAsync(httpRequest, ct));

        group.MapPost(AudioGateway.TasksStreamPath, async (
                AudioGateway audio,
                HttpRequest httpRequest,
                CancellationToken ct) =>
                await audio.HandleTasksStreamAsync(httpRequest, ct));

        group.MapPost(AudioGateway.TasksBatchPath, async (
                AudioGateway audio,
                HttpRequest httpRequest,
                CancellationToken ct) =>
                await audio.HandleTasksBatchAsync(httpRequest, ct));

        group.MapGet(AudioGateway.VoicesPath, async (
                AudioGateway audio,
                HttpRequest httpRequest,
                CancellationToken ct) =>
                await audio.HandleVoicesAsync(httpRequest, ct));

        group.MapGet(RealtimeGateway.Path, (
                RealtimeGateway realtime,
                HttpContext http,
                CancellationToken ct) =>
            realtime.HandleAsync(http, ct));

        group.MapGet("/v1/models", async (
                OpenAiHandler handler,
                HttpRequest httpRequest) =>
            {
                var task = httpRequest.Query.TryGetValue("task", out var taskValue) ? taskValue.ToString() : null;
                var result = await handler.HandleListModelsAsync(task);
                return Results.Json(result);
            });

        // Extended model listing with context size, output budget, and modality/tool support —
        // lets clients (e.g. the Sockless LLM Router VS Code Copilot provider) auto-populate
        // their model list without any manual per-model configuration.
        group.MapGet("/v1/models/capabilities", async (
                OpenAiHandler handler) =>
            {
                var result = await handler.HandleListModelCapabilitiesAsync();
                return Results.Json(result);
            });

        return app;
    }
}
