using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class QueuedPresetSwapTests
{
    private static readonly Guid ServerA = Guid.NewGuid();
    private static readonly Guid ServerB = Guid.NewGuid();
    private static readonly Guid PresetA = Guid.NewGuid();
    private static readonly Guid PresetB = Guid.NewGuid();
    private static readonly Guid OtherServerPreset = Guid.NewGuid();
    private static readonly Guid BatchPreset = Guid.NewGuid();
    private static readonly Guid UnavailablePreset = Guid.NewGuid();

    private static ServerInstance Server(Guid id, Guid? active) => new()
    {
        Id = id,
        Name = "srv",
        ActivePresetId = active,
        IsEnabled = true,
        Status = ServerStatus.Running,
        IsHealthy = true,
    };

    private static Dictionary<Guid, ModelPreset> Presets()
    {
        var map = new Dictionary<Guid, ModelPreset>
        {
            [PresetA] = new() { Id = PresetA, Name = "A", ServerInstanceId = ServerA },
            [PresetB] = new() { Id = PresetB, Name = "B", ServerInstanceId = ServerA },
            [OtherServerPreset] = new() { Id = OtherServerPreset, Name = "Other", ServerInstanceId = ServerB },
            [BatchPreset] = new() { Id = BatchPreset, Name = "Batch", ServerInstanceId = ServerA, AdmissionClass = ModelAdmissionClass.Batch },
            [UnavailablePreset] = new() { Id = UnavailablePreset, Name = "Missing", ServerInstanceId = ServerA, IsModelAvailable = false },
        };
        return map;
    }

    private static RouteRequest Waiting(Guid presetId, params Guid[] candidateIds)
    {
        var req = new RouteRequest { ModelName = "m", PresetId = presetId };
        foreach (var c in candidateIds) req.CandidatePresetIds.Add(c);
        return req;
    }

    [Fact]
    public void ReturnsQueuedPresetHostedBySameServer()
    {
        var server = Server(ServerA, PresetA);
        var target = QueuedPresetSwap.FindPresetForServer(
            server, EngineModality.Text, [Waiting(PresetB)], Presets().GetValueOrDefault);
        Assert.Equal(PresetB, target);
    }

    [Fact]
    public void DoesNotSwapAwayFromActivePresetWithQueuedWork()
    {
        var server = Server(ServerA, PresetA);
        var target = QueuedPresetSwap.FindPresetForServer(
            server, EngineModality.Text, [Waiting(PresetA), Waiting(PresetB)], Presets().GetValueOrDefault);
        Assert.Null(target);
    }

    [Fact]
    public void UsesReplicaPoolCandidateOnSameServer()
    {
        var server = Server(ServerA, PresetA);
        var request = Waiting(PresetB, PresetB, OtherServerPreset);
        var target = QueuedPresetSwap.FindPresetForServer(
            server, EngineModality.Text, [request], Presets().GetValueOrDefault);
        Assert.Equal(PresetB, target);
    }

    [Theory]
    [InlineData("other-server")]
    [InlineData("batch")]
    [InlineData("unavailable")]
    public void SkipsUnsupportedPresets(string kind)
    {
        var server = Server(ServerA, PresetA);
        var id = kind switch
        {
            "other-server" => OtherServerPreset,
            "batch" => BatchPreset,
            _ => UnavailablePreset,
        };
        var target = QueuedPresetSwap.FindPresetForServer(
            server, EngineModality.Text, [Waiting(id)], Presets().GetValueOrDefault);
        Assert.Null(target);
    }

    [Fact]
    public void IgnoresOtherModalityAndMissingActivePreset()
    {
        var server = Server(ServerA, PresetA);
        var imageRequest = new RouteRequest { PresetId = PresetB, Modality = EngineModality.Image };
        Assert.Null(QueuedPresetSwap.FindPresetForServer(
            server, EngineModality.Text, [imageRequest], Presets().GetValueOrDefault));

        var idleServer = Server(ServerA, active: null);
        Assert.Null(QueuedPresetSwap.FindPresetForServer(
            idleServer, EngineModality.Text, [Waiting(PresetB)], Presets().GetValueOrDefault));
    }
}
