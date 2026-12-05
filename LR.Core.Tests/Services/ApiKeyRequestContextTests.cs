using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class ApiKeyRequestContextTests
{
    [Fact]
    public void AnyModelAllowed_AllowsWholeReplicaPool_WhenOneReplicaIsScoped()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var key = new ApiKey
        {
            AllowAllModels = false,
            AllowedPresets = [new ApiKeyModelPreset { ModelPresetId = second }],
        };
        var context = new ApiKeyRequestContext { CurrentKey = key };

        Assert.True(context.IsModelAllowed(second));
        Assert.False(context.IsModelAllowed(first));
        Assert.True(context.IsAnyModelAllowed([first, second]));
        Assert.False(context.IsAnyModelAllowed([first, Guid.NewGuid()]));
    }

    [Fact]
    public void AnyModelAllowed_IsTrue_ForAllowAllKey()
    {
        var context = new ApiKeyRequestContext
        {
            CurrentKey = new ApiKey { AllowAllModels = true },
        };

        Assert.True(context.IsAnyModelAllowed([Guid.NewGuid()]));
    }
}
