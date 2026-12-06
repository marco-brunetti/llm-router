using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

/// <summary>
/// Covers the small helper the server manager uses to decide whether a failed cold start must fail
/// queued requests or can leave them for another loaded replica of the same model.
/// </summary>
public class StartupFailureNotificationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;

    public StartupFailureNotificationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private ServerInstance Server(string name, ServerStatus status, bool healthy = true)
    {
        var server = new ServerInstance { Name = name, Status = status, IsHealthy = healthy };
        _context.ServerInstances.Add(server);
        _context.SaveChanges();
        return server;
    }

    private ModelPreset Preset(string name, ServerInstance server)
    {
        var preset = new ModelPreset { Name = name, ServerInstanceId = server.Id, ModelPath = $"/{name}.gguf" };
        _context.ModelPresets.Add(preset);
        _context.SaveChanges();
        return preset;
    }

    [Fact]
    public async Task FindsRunningSameNameReplica()
    {
        var failedServer = Server("s1", ServerStatus.Error, healthy: false);
        var replicaServer = Server("s2", ServerStatus.Running);
        var failed = Preset("a", failedServer);
        var replica = Preset("a", replicaServer);
        replicaServer.ActivePresetId = replica.Id;
        _context.SaveChanges();

        var alternatives = await StartupFailureNotification.FindUsableAlternativesAsync(_context, failed.Id);

        Assert.Equal(new[] { replica.Id }, alternatives);
    }

    [Fact]
    public async Task IgnoresUnhealthyStartingAndOtherModelReplicas()
    {
        var failedServer = Server("s1", ServerStatus.Error, healthy: false);
        var startingServer = Server("s2", ServerStatus.Starting, healthy: false);
        var unhealthyServer = Server("s3", ServerStatus.Running, healthy: false);
        var otherModelServer = Server("s4", ServerStatus.Running);

        var failed = Preset("a", failedServer);
        var starting = Preset("a", startingServer);
        var unhealthy = Preset("a", unhealthyServer);
        var otherModel = Preset("b", otherModelServer);
        Preset("a", otherModelServer); // same name, but that server runs a different preset
        startingServer.ActivePresetId = starting.Id;
        unhealthyServer.ActivePresetId = unhealthy.Id;
        otherModelServer.ActivePresetId = otherModel.Id;
        _context.SaveChanges();

        var alternatives = await StartupFailureNotification.FindUsableAlternativesAsync(_context, failed.Id);

        Assert.Empty(alternatives);
    }

    [Fact]
    public async Task ReturnsEmptyWhenThereIsNoReplica()
    {
        var server = Server("s1", ServerStatus.Error, healthy: false);
        var failed = Preset("a", server);

        Assert.Empty(await StartupFailureNotification.FindUsableAlternativesAsync(_context, failed.Id));
    }
}
