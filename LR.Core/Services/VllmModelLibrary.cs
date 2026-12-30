using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <inheritdoc cref="IVllmModelLibrary"/>
public sealed class VllmModelLibrary : IVllmModelLibrary
{
    private readonly LRDbContext _context;

    public VllmModelLibrary(LRDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<VllmModel>> GetModelsAsync(CancellationToken ct = default)
    {
        var models = await _context.VllmModels.Include(m => m.Recipes).AsNoTracking().ToListAsync(ct);
        foreach (var model in models)
            model.Recipes = OrderRecipes(model.Recipes);
        return models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Task<VllmRecipe?> GetRecipeAsync(Guid id, CancellationToken ct = default) =>
        _context.VllmRecipes.Include(r => r.VllmModel).AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);

    private static List<VllmRecipe> OrderRecipes(IEnumerable<VllmRecipe> recipes) =>
        recipes.OrderBy(r => r.Hardware ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
}
