using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// The vLLM models (Hugging Face repositories) the router knows about and the recipes saved for each.
/// </summary>
public interface IVllmModelLibrary
{
    /// <summary>Every model with its recipes, by name.</summary>
    Task<IReadOnlyList<VllmModel>> GetModelsAsync(CancellationToken ct = default);

    /// <summary>A recipe with its model.</summary>
    Task<VllmRecipe?> GetRecipeAsync(Guid id, CancellationToken ct = default);
}
