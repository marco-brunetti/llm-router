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

    [Fact]
    public void ValidateOverrides_TypedTargetsAcceptCanonicalAliasesAndRejectUnsafeValues()
    {
        var ok = DevelopmentPolicy.ValidateOverrides(Obj("{\"implementationTarget\":\"local:basalt-Agent-Venus-35B-A3B-NVFP4\",\"fastTarget\":\"external:fake-deepseek\",\"reviewTarget\":\"other-alias\"}"), "task");
        Assert.Equal("local:basalt-Agent-Venus-35B-A3B-NVFP4", ok["implementationTarget"]!.GetValue<string>());
        Assert.Equal("external:fake-deepseek", ok["fastTarget"]!.GetValue<string>());
        Assert.Equal("other-alias", ok["reviewTarget"]!.GetValue<string>());
        foreach (var bad in new[] { "https://evil.example/v1", "cmd:rm", "key:secret", "/etc/passwd", "..", "has space", "local:", "external:" })
        {
            var ex = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.ValidateOverrides(new JsonObject { ["implementationTarget"] = bad }, "task"));
            Assert.Equal("invalid_target", ex.Code);
        }
    }

    [Fact]
    public void Resolve_LegacyPresetsMigrateToLocalTargetsAndInheritRoles()
    {
        var policy = DevelopmentPolicy.Resolve(Obj("{\"implementationPreset\":\"basalt-A\",\"fastPreset\":\"basalt-B\"}"), null, null, null, true, new HashSet<string> { "basalt-A", "basalt-B" });
        Assert.Equal("local:basalt-A", policy["implementationTarget"]!.GetValue<string>());
        Assert.Equal("local:basalt-B", policy["fastTarget"]!.GetValue<string>());
        Assert.Equal("local:basalt-A", policy["reviewTarget"]!.GetValue<string>());
        Assert.Equal("basalt-A", policy["implementationPreset"]!.GetValue<string>());
        Assert.Equal("local", policy["targets"]!["implementation"]!["kind"]!.GetValue<string>());
        Assert.False(policy["targets"]!["implementation"]!["disclosure"]!["leavesMachine"]!.GetValue<bool>());
        Assert.Equal("implementationPreset", policy["sources"]!["reviewTarget"]!.GetValue<string>());
    }

    [Fact]
    public void Resolve_ExternalTargetsRequireBothSwitchAndRegistrationWithLimitsAndDisclosure()
    {
        var targets = new Dictionary<string, JsonObject>
        {
            ["fake"] = Obj("{\"alias\":\"fake\",\"provider\":\"fakedeepseek\",\"model\":\"deepseek-v4.1-flash\",\"enabled\":true,\"limits\":{\"maxRequestsPerRun\":4,\"maxOutputTokens\":1024},\"disclosure\":{\"items\":[\"prompts\"],\"summary\":\"Prompts leave.\"}}"),
            ["off"] = Obj("{\"alias\":\"off\",\"provider\":\"p\",\"model\":\"m\",\"enabled\":false}")
        };
        var presets = new HashSet<string> { "basalt-A" };
        var disabled = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.Resolve(Obj("{\"implementationPreset\":\"basalt-A\",\"implementationTarget\":\"external:fake\"}"), null, null, null, true, presets, null, false, targets, false));
        Assert.Equal("external_disabled", disabled.Code);
        var missing = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.Resolve(Obj("{\"implementationPreset\":\"basalt-A\",\"implementationTarget\":\"external:nope\"}"), null, null, null, true, presets, null, false, targets, true));
        Assert.Equal("external_target_not_registered", missing.Code);
        var off = Assert.Throws<DevelopmentApiException>(() => DevelopmentPolicy.Resolve(Obj("{\"implementationPreset\":\"basalt-A\",\"implementationTarget\":\"external:off\"}"), null, null, null, true, presets, null, false, targets, true));
        Assert.Equal("external_target_disabled", off.Code);
        var policy = DevelopmentPolicy.Resolve(Obj("{\"implementationPreset\":\"basalt-A\",\"implementationTarget\":\"external:fake\"}"), null, Obj("{\"fastTarget\":\"local:basalt-A\"}"), null, true, presets, null, false, targets, true);
        var impl = policy["targets"]!["implementation"]!;
        Assert.Equal("external:fake", impl["target"]!.GetValue<string>());
        Assert.Equal("external", impl["kind"]!.GetValue<string>());
        Assert.Equal("fakedeepseek", impl["provider"]!.GetValue<string>());
        Assert.Equal("deepseek-v4.1-flash", impl["model"]!.GetValue<string>());
        Assert.Equal(4, impl["limits"]!["maxRequestsPerRun"]!.GetValue<int>());
        Assert.True(impl["consentRequired"]!.GetValue<bool>());
        Assert.True(impl["disclosure"]!["leavesMachine"]!.GetValue<bool>());
        Assert.Equal("external:fake", policy["reviewTarget"]!.GetValue<string>());
        Assert.Equal("local:basalt-A", policy["fastTarget"]!.GetValue<string>());
        Assert.Null(policy["implementationPreset"]);
        Assert.Equal("session", policy["targets"]!["fast"]!["source"]!.GetValue<string>());
    }
}
