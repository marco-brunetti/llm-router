using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class BackendTimeoutPolicyTests
{
    [Fact]
    public void UsesGlobalTimeout_WhenNoPresetOverridesIt()
    {
        Assert.Equal(300, BackendTimeoutPolicy.Resolve(300, [new ModelPreset()]));
        Assert.Equal(300, BackendTimeoutPolicy.Resolve(300, []));
        Assert.Equal(300, BackendTimeoutPolicy.Resolve(300, null));
    }

    [Fact]
    public void PresetOverrideWins_OverTheGlobalTimeout()
    {
        var preset = new ModelPreset { BackendTimeoutSeconds = 1800 };
        Assert.Equal(1800, BackendTimeoutPolicy.Resolve(300, [preset]));
    }

    [Fact]
    public void ReplicaPoolUsesTheLargestOverride()
    {
        var presets = new[]
        {
            new ModelPreset { BackendTimeoutSeconds = 900 },
            new ModelPreset { BackendTimeoutSeconds = 1800 },
            new ModelPreset(),
        };
        Assert.Equal(1800, BackendTimeoutPolicy.Resolve(300, presets));
    }

    [Fact]
    public void ZeroOrNullOverride_InheritsTheGlobalTimeout()
    {
        Assert.Equal(300, BackendTimeoutPolicy.Resolve(300, [new ModelPreset { BackendTimeoutSeconds = 0 }]));
        Assert.Equal(300, BackendTimeoutPolicy.Resolve(300, [new ModelPreset { BackendTimeoutSeconds = null }]));
    }

    [Fact]
    public void ZeroGlobal_WithAnOverride_StillUsesTheOverride()
    {
        Assert.Equal(1800, BackendTimeoutPolicy.Resolve(0, [new ModelPreset { BackendTimeoutSeconds = 1800 }]));
    }

    [Fact]
    public void ZeroGlobal_WithoutAnOverride_MeansNoTimeout()
    {
        Assert.Equal(0, BackendTimeoutPolicy.Resolve(0, [new ModelPreset()]));
    }
}
