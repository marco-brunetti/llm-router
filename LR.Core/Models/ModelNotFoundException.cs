namespace LR.Core.Models;

/// <summary>
/// A request named a model that no preset (and therefore no server) serves. Thrown by the
/// routing engine so the gateway can answer 404 <c>model_not_found</c> instead of silently
/// routing the request to an unrelated server.
/// </summary>
public sealed class ModelNotFoundException(string modelName)
    : InvalidOperationException($"Model '{modelName}' is not registered. Add a preset with that name, or use one of the models from /v1/models.")
{
    public string ModelName { get; } = modelName;
}
