using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace LR.Core.Data;

/// <summary>
/// Design-time factory for EF Core migrations.
/// Provides a DbContext instance without requiring the full DI container.
/// </summary>
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<LRDbContext>
{
    public LRDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<LRDbContext>();
        // Same override as the application host, so `dotnet ef` tooling and `--migrate-only`
        // agree on which database is being migrated.
        var dbPath = Environment.GetEnvironmentVariable("LR_DB_PATH");
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "lr.db");
        }
        dbPath = Path.GetFullPath(dbPath);
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        var connectionString = $"Data Source={dbPath}";
        optionsBuilder.UseSqlite(connectionString);

        return new LRDbContext(optionsBuilder.Options);
    }
}
