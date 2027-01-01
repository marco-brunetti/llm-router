using System.Text.Json.Nodes;

using LR.Core.Services.Development;

namespace LR.Core.Tests.Services;

public class DevelopmentPolicyTests
{
    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void ValidateOverrides_RejectsUnavailableModesAndUnknownFields()
    {
        var ex1 = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateOverrides(Obj("{\"mode\":\"router-led\"}"), "session"));
        Assert.Equal("mode_unavailable", ex1.Code);
        var ex2 = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateOverrides(Obj("{\"mode\":\"local-led\"}"), "task"));
        Assert.Equal("mode_unavailable", ex2.Code);
        var ex3 = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateOverrides(Obj("{\"bogus\":1}"), "project"));
        Assert.Equal("unknown_field", ex3.Code);
        Assert.Equal("teacher-led", DevelopmentPolicy.ValidateOverrides(Obj("{\"mode\":\"teacher\"}"), "session")["mode"]!.GetValue<string>());
    }

    [Fact]
    public void ValidateOverrides_EnforcesCeilingsAndRanges()
    {
        var ceiling = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateOverrides(Obj("{\"maxAttempts\":4}"), "task"));
        Assert.Equal("ceiling_exceeded", ceiling.Code);
        Assert.Equal(422, ceiling.StatusCode);
        var low = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateOverrides(Obj("{\"reportLimitBytes\":10}"), "task"));
        Assert.Equal("below_minimum", low.Code);
        var bad = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateOverrides(Obj("{\"reviewTriggers\":[\"nope\"]}"), "task"));
        Assert.Equal("invalid_value", bad.Code);
        var empty = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateOverrides(Obj("{\"implementationPreset\":\"\"}"), "task"));
        Assert.Equal("invalid_preset", empty.Code);
        Assert.Null(DevelopmentPolicy.ValidateOverrides(Obj("{\"quality\":null}"), "session")["quality"]);
    }

    [Fact]
    public void Resolve_AppliesPrecedenceProfileAndSources()
    {
        var global = Obj("{\"quality\":\"economy\",\"reportLimitBytes\":2048}");
        var project = Obj("{\"quality\":\"maximum\"}");
        var session = Obj("{\"requireReviewBeforeApply\":false}");
        var task = Obj("{\"maxAttempts\":2}");
        var policy = DevelopmentPolicy.Resolve(global, project, session, task, true, new HashSet<string> { "basalt-Agent-Venus-35B-A3B-NVFP4" }, null, false);
        Assert.Equal("teacher-led", policy["mode"]!.GetValue<string>());
        Assert.Equal("maximum", policy["quality"]!.GetValue<string>());
        Assert.Equal("project", policy["sources"]!["quality"]!.GetValue<string>());
        Assert.False(policy["requireReviewBeforeApply"]!.GetValue<bool>());
        Assert.Equal("session", policy["sources"]!["requireReviewBeforeApply"]!.GetValue<string>());
        Assert.Equal(2048, policy["reportLimitBytes"]!.GetValue<int>());
        Assert.Equal("global", policy["sources"]!["reportLimitBytes"]!.GetValue<string>());
        Assert.Equal(2, policy["maxAttempts"]!.GetValue<int>());
        Assert.Equal(1, policy["maxRepairs"]!.GetValue<int>());
        Assert.Equal("task", policy["sources"]!["maxAttempts"]!.GetValue<string>());
        Assert.Equal(1, policy["concurrentWriters"]!.GetValue<int>());
    }

    [Fact]
    public void Resolve_DisabledAndPresetValidation()
    {
        var disabled = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.Resolve(null, null, null, null, false));
        Assert.Equal("feature_disabled", disabled.Code);
        var unavailable = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.Resolve(null, null, null, null, true, new HashSet<string> { "other" }));
        Assert.Equal("preset_unavailable", unavailable.Code);
        var missing = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.Resolve(null, null, null, null, true, new HashSet<string> { "p" }));
        Assert.Equal("preset_unavailable", missing.Code);
        var policy = DevelopmentPolicy.Resolve(null, null, null, null, true, new HashSet<string> { "basalt-Agent-Venus-35B-A3B-NVFP4" });
        Assert.Equal("basalt-Agent-Venus-35B-A3B-NVFP4", policy["implementationPreset"]!.GetValue<string>());
        Assert.Equal("basalt-Agent-Venus-35B-A3B-NVFP4", policy["fastPreset"]!.GetValue<string>());
    }

    [Fact]
    public void GlobalUpdate_RequiresNonNullForRequiredFieldsAndAllowsProfileNulls()
    {
        var ok = DevelopmentPolicy.ValidateGlobalUpdate(Obj("{\"enabled\":true,\"reviewTriggers\":null,\"defaultQuality\":\"economy\"}"));
        Assert.True(ok["enabled"]!.GetValue<bool>());
        Assert.Null(ok["reviewTriggers"]);
        Assert.Equal("economy", ok["defaultQuality"]!.GetValue<string>());
        var bad = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateGlobalUpdate(Obj("{\"maxAttempts\":null}")));
        Assert.Equal("invalid_value", bad.Code);
        var mode = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateGlobalUpdate(Obj("{\"defaultMode\":\"router-led\"}")));
        Assert.Equal("mode_unavailable", mode.Code);
    }
}
