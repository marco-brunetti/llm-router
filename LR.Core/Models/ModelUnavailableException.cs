namespace LR.Core.Models;

/// <summary>
/// The model is registered, but every replica that could serve it is disabled or unavailable for
/// policy reasons. This is distinct from <see cref="ModelNotFoundException"/> (unknown name).
/// </summary>
public sealed class ModelUnavailableException(string modelName, string? message = null)
    : Exception(message ?? $"Model '{modelName}' is registered but has no enabled replica available right now.")
{
    public string ModelName { get; } = modelName;
}
