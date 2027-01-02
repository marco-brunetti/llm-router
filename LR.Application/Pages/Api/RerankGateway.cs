using Microsoft.Extensions.Logging;

using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Pages.Api;

/// <summary>
/// Gateway pipeline for <c>POST /v1/rerank</c>: resolves the requested preset, enforces API-key
/// scoping, routes (including cold start / model swap / queueing) and forwards the client body
/// verbatim to llama.cpp's <c>/v1/rerank</c>, returning the engine's Jina/TEI-shaped JSON as-is.
/// The preset must be launched with reranking enabled (<c>Reranking</c> / <c>--reranking</c>);
/// a preset without it is rejected here with a clear 400 before any server is touched.
/// </summary>
public class RerankGateway(
    ILogger<RerankGateway> logger,
    IServerManager serverManager,
    IPresetManager presetManager,
    IRoutingEngine routingEngine,
    IRequestQueueService queue,
    IApiRequestLogger requestLogger,
    GatewaySettings gatewaySettings,
    IApiKeyRequestContext apiKeyContext,
    IApiKeyUsageService usage)
    : PassthroughGateway(logger, serverManager, presetManager, routingEngine, queue, requestLogger, gatewaySettings, apiKeyContext, usage)
{
    public const string Path = "/v1/rerank";
    private const string BackendEndpoint = "/v1/rerank";

    /// <param name="protocol">The client-facing protocol, for the request log.</param>
    /// <param name="endpointPath">The client-facing path, for the request log.</param>
    /// <param name="incomingBody">The client's original request body, for the request log.</param>
    /// <param name="model">The requested model (preset) name.</param>
    /// <param name="backendPayload">A valid llama.cpp rerank request body.</param>
    public async Task<PassthroughResult> RerankAsync(
        ApiProtocol protocol,
        string endpointPath,
        string incomingBody,
        string? model,
        string backendPayload,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(model))
            return new PassthroughResult(null, 400, "Missing 'model' in request body.");

        var candidates = PresetManager.FindAllByModelName(model);
        if (candidates.Count == 0)
            return new PassthroughResult(null, 404, $"Model '{model}' not found.");

        var allowed = candidates.Where(p => ApiKeyContext.IsModelAllowed(p.Id)).ToList();
        if (allowed.Count == 0)
            return new PassthroughResult(null, 403, $"Model '{model}' is not accessible with this API key.");

        var preset = allowed.FirstOrDefault(p => PresetTaskClassifier.SupportsRerank(p, EngineModality.Text));
        if (preset is null)
            return new PassthroughResult(null, 400, $"Model '{model}' is not a rerank model — enable Reranking on its preset.");

        return await ForwardAsync(protocol, endpointPath, incomingBody, preset, BackendEndpoint, backendPayload,
            r => RerankResponseInspector.Summarize(r.Payload, r.PromptTokensProcessed), cancellationToken);
    }
}
