using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.EngineBuilds;

namespace LR.Core.Tests.Services;

/// <summary>
/// Compile recipes across engines: built-in templates are seeded idempotently for llama.cpp and
/// stable-diffusion.cpp without name collisions, and source-build version tags follow each
/// engine's tag scheme.
/// </summary>
public sealed class EngineRecipeTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly EngineBuildManager _manager;

    public EngineRecipeTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _manager = new EngineBuildManager(_context, [new LlamaCppInstallHandler(), new SdCppInstallHandler()]);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Seed_AddsBuiltInsPerEngine_AndIsIdempotent()
    {
        await _manager.SeedBuiltInRecipesAsync();
        await _manager.SeedBuiltInRecipesAsync();

        var all = await _context.LlamaCppBuildRecipes.ToListAsync();
        var llama = all.Where(r => r.Engine == ServerEngine.LlamaCpp).ToList();
        var sd = all.Where(r => r.Engine == ServerEngine.StableDiffusionCpp).ToList();

        Assert.Equal(BuiltInRecipeTemplates.All().Count(), all.Count);
        Assert.Contains(llama, r => r.Name == "SYCL FP32");
        Assert.Contains(sd, r => r.Name == "SYCL FP32");
        Assert.All(sd, r => Assert.Equal(LlamaCppBuildRecipe.DefaultRepoUrl(ServerEngine.StableDiffusionCpp), r.GitRepoUrl));
    }

    [Fact]
    public void SdCppSyclTemplates_UseSdSwitchAndOneApi()
    {
        var sycl = BuiltInRecipeTemplates.All()
            .Where(r => r.Engine == ServerEngine.StableDiffusionCpp && r.BackendType == BackendType.Sycl)
            .ToList();

        Assert.Equal(2, sycl.Count);
        Assert.All(sycl, r =>
        {
            Assert.Contains("-DSD_SYCL=ON", r.CMakeArgs);
            Assert.DoesNotContain(r.CMakeArgs, a => a.StartsWith("-DLLAMA_"));
            Assert.Contains("setvars", r.EnvironmentSetupCommand);
        });
        Assert.Contains(sycl, r => r.CMakeArgs.Contains("-DGGML_SYCL_F16=ON"));
    }

    [Fact]
    public void BuiltInNames_AreUniquePerEngine()
    {
        var dupes = BuiltInRecipeTemplates.All()
            .GroupBy(r => (r.Engine, r.Name.ToLowerInvariant()))
            .Where(g => g.Count() > 1)
            .Select(g => g.Key);
        Assert.Empty(dupes);
    }

    [Fact]
    public void VersionTags_FollowEachEnginesScheme()
    {
        // A sha that starts with "b" must not be mistaken for a llama.cpp build number.
        Assert.Equal("master-512-b1c2d3e", SdCppReleaseProfile.Instance.VersionTagOf("master-512-b1c2d3e"));
        Assert.Equal("b6512", LlamaCppReleaseProfile.Instance.VersionTagOf("b6512-3-gdeadbee"));
    }
}
