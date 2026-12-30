using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// Manages the registry of managed engine builds and the reusable compile recipes. CRUD +
/// reconciliation. Modelled on <see cref="IModelLibrary"/>.
/// </summary>
public interface IEngineBuildManager
{
    /// <summary>Removes a build from the registry, optionally deleting its install folder too.
    /// Servers bound to it have their link cleared.</summary>
    Task<bool> DeleteBuildAsync(Guid id, bool deleteFiles);

    /// <summary>Inserts the built-in recipe templates if they aren't present yet. Idempotent.</summary>
    Task SeedBuiltInRecipesAsync(CancellationToken ct = default);

    /// <summary>Marks builds whose install folder has gone missing, and refreshes folder sizes.</summary>
    Task ReconcileAsync(CancellationToken ct = default);
}
