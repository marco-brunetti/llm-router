using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.EngineBuilds;

namespace LR.Core.Tests.Services;

/// <summary>
/// The vLLM model library's read side: models come back by name with their recipes ordered for
/// display, and a recipe comes back with the model it belongs to.
/// </summary>
public sealed class VllmModelLibraryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly VllmModelLibrary _library;

    public VllmModelLibraryTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _library = new VllmModelLibrary(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task GetModels_ReturnsModelsByName_WithRecipesOrderedForDisplay()
    {
        var zeta = new VllmModel { HfId = "org/zeta", Name = "zeta" };
        var alpha = new VllmModel { HfId = "org/alpha", Name = "Alpha" };
        _context.VllmModels.AddRange(zeta, alpha);
        _context.VllmRecipes.AddRange(
            new VllmRecipe { VllmModelId = zeta.Id, Name = "Beth", Hardware = "rtx_5090", ServedModel = "org/zeta", Settings = new() { [VllmPresetSettings.MaxModelLen] = "32k" } },
            new VllmRecipe { VllmModelId = zeta.Id, Name = "Default", Hardware = null, ServedModel = "org/zeta" },
            new VllmRecipe { VllmModelId = zeta.Id, Name = "Zed", Hardware = "arc_pro_b70", ServedModel = "org/zeta" });
        await _context.SaveChangesAsync();

        var models = await _library.GetModelsAsync();

        Assert.Equal(["Alpha", "zeta"], models.Select(m => m.Name));
        Assert.Empty(models[0].Recipes);
        var zetaRecipes = models.Single(m => m.Id == zeta.Id).Recipes;
        Assert.Equal(["Default", "Zed", "Beth"], zetaRecipes.Select(r => r.Name));
        Assert.Equal("32k", zetaRecipes.Single(r => r.Name == "Beth").Settings[VllmPresetSettings.MaxModelLen]);
    }

    [Fact]
    public async Task GetRecipe_ReturnsTheRecipeWithItsModel_OrNullWhenMissing()
    {
        var model = new VllmModel { HfId = "Qwen/Qwen3-8B", Name = "Qwen3-8B", Provider = "Qwen" };
        var recipe = new VllmRecipe
        {
            VllmModelId = model.Id,
            Name = "Fast",
            Origin = VllmRecipeOrigin.Custom,
            Hardware = "arc_pro_b70",
            ServedModel = "Qwen/Qwen3-8B",
            Settings = new() { [VllmPresetSettings.MaxModelLen] = "16k" },
        };
        _context.VllmModels.Add(model);
        _context.VllmRecipes.Add(recipe);
        await _context.SaveChangesAsync();

        var loaded = await _library.GetRecipeAsync(recipe.Id);

        Assert.NotNull(loaded);
        Assert.Equal("Fast", loaded.Name);
        Assert.Equal(VllmRecipeOrigin.Custom, loaded.Origin);
        Assert.Equal("16k", loaded.Settings[VllmPresetSettings.MaxModelLen]);
        Assert.NotNull(loaded.VllmModel);
        Assert.Equal("Qwen/Qwen3-8B", loaded.VllmModel!.HfId);
        Assert.Null(await _library.GetRecipeAsync(Guid.NewGuid()));
    }
}
