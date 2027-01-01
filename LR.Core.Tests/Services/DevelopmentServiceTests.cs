using System.Text.Json.Nodes;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services.Development;

namespace LR.Core.Tests.Services;

public class DevelopmentServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly DevelopmentService _service;
    private readonly DevelopmentPrincipal _admin = new(true, null, null, "test-admin");
    private readonly string _tokenFile = Path.Combine(Path.GetTempPath(), $"lr-guided-test-{Guid.NewGuid():N}.token");

    public DevelopmentServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _service = new DevelopmentService(_context, new DevelopmentAdminTokenStore(_tokenFile));
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
        try { File.Delete(_tokenFile); } catch { }
    }

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static string Str(JsonNode? n) => n is null ? "" : n.ToJsonString().Trim('"');
    private static int IntOf(JsonNode? n) => int.Parse(n!.ToJsonString());
    private static long LongOf(JsonNode? n) => long.Parse(n!.ToJsonString());
    private static Guid GuidOf(JsonNode? n) => Guid.Parse(n!.ToJsonString().Trim('"'));

    private async Task SeedPresetsAsync(bool onlinePresetAvailable = true)
    {
        var server = new ServerInstance { Id = Guid.NewGuid(), Name = "Basalt-4070", Engine = ServerEngine.Basalt, Status = ServerStatus.Idle, IsEnabled = true, IsHealthy = true, MaxRestarts = 3, Priority = 0 };
        _context.ServerInstances.Add(server);
        _context.ModelPresets.Add(new ModelPreset { Id = Guid.NewGuid(), Name = "basalt-Agent-Venus-35B-A3B-NVFP4", ServerInstanceId = server.Id, ModelPath = "/tmp/fake.basalt", IsModelAvailable = true, ContextSize = 162000, Flags = new Dictionary<string, string>(), EngineSettings = new Dictionary<string, string>() });
        _context.ModelPresets.Add(new ModelPreset { Id = Guid.NewGuid(), Name = "basalt-Offline", ServerInstanceId = server.Id, ModelPath = "/tmp/missing.basalt", IsModelAvailable = false, ModelUnavailableReason = "missing", ContextSize = 162000, Flags = new Dictionary<string, string>(), EngineSettings = new Dictionary<string, string>() });
        await _context.SaveChangesAsync();
    }

    private async Task EnableAsync()
    {
        var s = await _service.GetSettingsAsync();
        await _service.UpdateSettingsAsync(Obj($"{{\"enabled\":true,\"expectedRevision\":{s.Revision}}}"), _admin, default);
    }

    private async Task<(Guid CredentialId, string Token)> CreateBridgeAsync(string projectId)
    {
        var res = await _service.CreateCredentialAsync(Obj($"{{\"projectId\":\"{projectId}\",\"name\":\"test\"}}"), _admin, default);
        return (GuidOf(res["credential"]!["id"]), Str(res["token"]));
    }

    [Fact]
    public async Task Settings_DefaultDisabled_ValidationAndSelectors()
    {
        await SeedPresetsAsync();
        var settings = await _service.GetSettingsAsync();
        Assert.False(settings.Enabled);
        var (settingsJson, selectors, effective) = await _service.GetSettingsResponseAsync(null, default);
        Assert.False(settingsJson["enabled"]!.GetValue<bool>());
        var presets = selectors["presets"]!.AsArray().OfType<JsonObject>().ToDictionary(p => p["name"]!.GetValue<string>());
        Assert.True(presets["basalt-Agent-Venus-35B-A3B-NVFP4"]["available"]!.GetValue<bool>());
        Assert.False(presets["basalt-Offline"]["available"]!.GetValue<bool>());
        Assert.Equal("balanced", effective["quality"]!.GetValue<string>());

        var ex = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.UpdateSettingsAsync(Obj($"{{\"defaultMode\":\"router-led\",\"expectedRevision\":{settings.Revision}}}"), _admin, default));
        Assert.Equal("mode_unavailable", ex.Code);
        var stale = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.UpdateSettingsAsync(Obj("{\"enabled\":true,\"expectedRevision\":999}"), _admin, default));
        Assert.Equal("stale_revision", stale.Code);
        var missing = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.UpdateSettingsAsync(Obj($"{{\"implementationPreset\":\"nope\",\"expectedRevision\":{settings.Revision}}}"), _admin, default));
        Assert.Equal("preset_unavailable", missing.Code);
        var updated = await _service.UpdateSettingsAsync(Obj($"{{\"enabled\":true,\"defaultQuality\":\"economy\",\"expectedRevision\":{settings.Revision}}}"), _admin, default);
        Assert.True(updated["settings"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("economy", updated["settings"]!["defaultQuality"]!.GetValue<string>());
        var disabled = await _service.ResetSettingsAsync(Obj($"{{\"expectedRevision\":{LongOf(updated["settings"]!["revision"])}}}"), _admin, default);
        Assert.False(disabled["settings"]!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Sessions_ProjectPrecedenceAndIsolation()
    {
        await SeedPresetsAsync();
        await EnableAsync();
        var project = "p_test";
        var prefs = await _service.GetProjectPreferencesAsync(project, default);
        Assert.Equal(0, IntOf(prefs["revision"]));
        var saved = await _service.UpdateProjectPreferencesAsync(project, Obj("{\"expectedRevision\":0,\"overrides\":{\"quality\":\"economy\"}}"), _admin, default);
        Assert.Equal(1, IntOf(saved["revision"]));
        var stale = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.UpdateProjectPreferencesAsync(project, Obj("{\"expectedRevision\":0,\"overrides\":{}}"), _admin, default));
        Assert.Equal("stale_revision", stale.Code);

        var a = await _service.OpenSessionAsync(Obj($"{{\"projectId\":\"{project}\",\"clientId\":\"a\",\"overrides\":{{\"quality\":\"maximum\"}}}}"), _admin, default);
        var b = await _service.OpenSessionAsync(Obj($"{{\"projectId\":\"{project}\",\"clientId\":\"b\"}}"), _admin, default);
        Assert.Equal("maximum", a["effectivePolicy"]!["quality"]!.GetValue<string>());
        Assert.True(a["effectivePolicy"]!["requireReviewBeforeApply"]!.GetValue<bool>());
        Assert.Equal("economy", b["effectivePolicy"]!["quality"]!.GetValue<string>());
        Assert.False(b["effectivePolicy"]!["requireReviewBeforeApply"]!.GetValue<bool>());
        var sidA = GuidOf(a["session"]!["id"]);
        var sidB = GuidOf(b["session"]!["id"]);
        var upd = await _service.UpdateSessionAsync(sidA, Obj("{\"expectedRevision\":1,\"overrides\":{\"quality\":\"balanced\"}}"), _admin, null, default);
        Assert.Equal("balanced", upd["effectivePolicy"]!["quality"]!.GetValue<string>());
        var gotB = await _service.GetSessionAsync(sidB, _admin, null, default);
        Assert.Equal("economy", gotB["effectivePolicy"]!["quality"]!.GetValue<string>());
        var paused = await _service.SessionActionAsync(sidA, "pause", Obj("{}"), _admin, null, default);
        Assert.Equal("paused", paused["session"]!["state"]!.GetValue<string>());
        var taskRejected = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.RegisterTaskAsync(Obj($"{{\"projectId\":\"{project}\",\"sessionId\":\"{sidA}\",\"kind\":\"implement\",\"objective\":\"x\",\"scope\":[\"a.py\"]}}"), null, _admin, null, default));
        Assert.Equal("session_paused", taskRejected.Code);
    }

    [Fact]
    public async Task Tasks_Leases_Events_Attempts_ApplyAndCredentials()
    {
        await SeedPresetsAsync();
        await EnableAsync();
        var project = "p_flow";
        var (credId, token) = await CreateBridgeAsync(project);
        var principal = await _service.AuthenticateAsync("Bearer " + token, default);
        Assert.NotNull(principal);
        Assert.Equal(project, principal!.ProjectId);
        Assert.Null(await _service.AuthenticateAsync("Bearer bad", default));
        var credOther = await _service.CreateCredentialAsync(Obj("{\"projectId\":\"p_other\"}"), _admin, default);
        var otherPrincipal = await _service.AuthenticateAsync("Bearer " + credOther["token"]!.GetValue<string>(), default);
        Assert.NotNull(otherPrincipal);

        var session = await _service.OpenSessionAsync(Obj($"{{\"projectId\":\"{project}\",\"clientId\":\"c\"}}"), _admin, default);
        var sid = GuidOf(session["session"]!["id"]);
        var body = Obj($"{{\"projectId\":\"{project}\",\"sessionId\":\"{sid}\",\"kind\":\"implement\",\"objective\":\"Fix\",\"scope\":[\"inventory.py\"],\"checks\":[\"py-unittest\"],\"maxAttempts\":2}}");
        var t1 = await _service.RegisterTaskAsync(body, "idem", _admin, null, default);
        var t2 = await _service.RegisterTaskAsync(body, "idem", _admin, null, default);
        Assert.True(t1["created"]!.GetValue<bool>());
        Assert.False(t2["created"]!.GetValue<bool>());
        var tid = GuidOf(t1["task"]!["id"]);

        var acquireBody = Obj($"{{\"keys\":[\"workspace:{project}\",\"capacity:server:Basalt-4070\"],\"holderId\":\"h1\",\"taskId\":\"{tid}\",\"ttlSeconds\":20}}");
        var leases = await _service.AcquireLeasesAsync(acquireBody, _admin, default);
        Assert.Equal(2, leases["leases"]!.AsArray().Count);
        var proof = new JsonArray();
        foreach (var l in leases["leases"]!.AsArray().OfType<JsonObject>())
            proof.Add(new JsonObject { ["leaseKey"] = l["leaseKey"]!.GetValue<string>(), ["fencingToken"] = l["fencingToken"]!.GetValue<long>() });
        var conflict = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.AcquireLeasesAsync(Obj($"{{\"keys\":[\"workspace:{project}\"],\"holderId\":\"h2\",\"taskId\":\"{tid}\",\"ttlSeconds\":20}}"), _admin, default));
        Assert.Equal("lease_conflict", conflict.Code);

        var prep = await _service.PostEventsAsync(tid, Obj($"{{\"state\":\"preparing\",\"events\":[{{\"sequence\":2,\"type\":\"state\",\"payload\":{{\"state\":\"preparing\"}}}}],\"leases\":{proof.ToJsonString()}}}"), principal!, default);
        Assert.Equal("preparing", prep["taskState"]!.GetValue<string>());
        // duplicate same sequence is idempotent; conflicting payload rejected
        await _service.PostEventsAsync(tid, Obj($"{{\"events\":[{{\"sequence\":2,\"type\":\"state\",\"payload\":{{\"state\":\"preparing\"}}}}],\"leases\":{proof.ToJsonString()}}}"), principal!, default);
        var dupConflict = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.PostEventsAsync(tid, Obj($"{{\"events\":[{{\"sequence\":2,\"type\":\"state\",\"payload\":{{\"state\":\"running\"}}}}],\"leases\":{proof.ToJsonString()}}}"), principal!, default));
        Assert.Equal("duplicate_sequence_conflict", dupConflict.Code);

        // cross-project access denied
        await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.GetTaskAsync(tid, otherPrincipal!, default));
        var attempt = await _service.RecordAttemptAsync(tid, Obj($"{{\"attemptNumber\":1,\"state\":\"completed\",\"processSuccess\":true,\"taskSuccess\":false,\"diffDigest\":\"d1\",\"failureCode\":\"checks_failed\",\"leases\":{proof.ToJsonString()}}}"), principal!, default);
        Assert.True(attempt["created"]!.GetValue<bool>());
        await _service.PostEventsAsync(tid, Obj($"{{\"state\":\"running\",\"leases\":{proof.ToJsonString()}}}"), principal!, default);
        await _service.PostEventsAsync(tid, Obj($"{{\"state\":\"validating\",\"leases\":{proof.ToJsonString()}}}"), principal!, default);
        await _service.PostEventsAsync(tid, Obj($"{{\"state\":\"awaiting_review\",\"leases\":{proof.ToJsonString()}}}"), principal!, default);
        var noLease = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.PostApplyResultAsync(tid, Obj("{\"digest\":\"d1\",\"state\":\"completed\"}"), principal!, default));
        Assert.Equal("lease_lost", noLease.Code);
        var wrongDigest = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.PostApplyResultAsync(tid, Obj($"{{\"digest\":\"wrong\",\"state\":\"completed\",\"leases\":{proof.ToJsonString()}}}"), principal!, default));
        Assert.Equal("stale_digest", wrongDigest.Code);
        var applied = await _service.PostApplyResultAsync(tid, Obj($"{{\"digest\":\"d1\",\"state\":\"completed\",\"leases\":{proof.ToJsonString()}}}"), principal!, default);
        Assert.Equal("completed", applied["task"]!["state"]!.GetValue<string>());
        var idem = await _service.PostApplyResultAsync(tid, Obj($"{{\"digest\":\"d1\",\"state\":\"completed\",\"leases\":{proof.ToJsonString()}}}"), principal!, default);
        Assert.True(idem["idempotent"]!.GetValue<bool>());

        // rotation & revocation
        var revoked = await _service.RevokeCredentialAsync(credId, _admin, default);
        Assert.False(revoked["credential"]!["enabled"]!.GetValue<bool>());
        Assert.Null(await _service.AuthenticateAsync("Bearer " + token, default));
        var (cred2, token2) = await CreateBridgeAsync(project);
        var rotated = await _service.RotateCredentialAsync(cred2, _admin, default);
        Assert.Null(await _service.AuthenticateAsync("Bearer " + token2, default));
        Assert.NotNull(await _service.AuthenticateAsync("Bearer " + rotated["token"]!.GetValue<string>(), default));
    }

    [Fact]
    public async Task Phase15_SettingsTargetsUsageHistoryAndSanitizedExternalMetadata()
    {
        await SeedPresetsAsync();
        var settings = await _service.GetSettingsAsync();
        Assert.True(settings.UsageHistoryEnabled);
        Assert.Equal(365, settings.UsageHistoryRetentionDays);
        Assert.False(settings.ExternalEnabled);
        // host-local fields are rejected by router metadata endpoint
        var forbidden = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.RegisterExternalTargetAsync(Obj("{\"alias\":\"fake\",\"provider\":\"fakedeepseek\",\"model\":\"student\",\"secretRef\":\"env:KEY\"}"), _admin, default));
        Assert.Equal("secret_not_allowed", forbidden.Code);
        var badLimits = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.RegisterExternalTargetAsync(Obj("{\"alias\":\"fake\",\"provider\":\"fakedeepseek\",\"model\":\"student\",\"limits\":{\"maxRetries\":9}}"), _admin, default));
        Assert.Equal("invalid_limits", badLimits.Code);
        var reg = await _service.RegisterExternalTargetAsync(Obj("{\"alias\":\"fake\",\"provider\":\"fakedeepseek\",\"model\":\"student\",\"enabled\":true,\"limits\":{\"maxRequestsPerRun\":4,\"maxOutputTokens\":512},\"disclosure\":{\"items\":[\"prompts\"],\"summary\":\"Prompts leave.\"}}"), _admin, default);
        Assert.Equal("fake", reg["target"]!["alias"]!.GetValue<string>());
        Assert.Equal(4, reg["target"]!["limits"]!["maxRequestsPerRun"]!.GetValue<int>());
        // selecting external while switch off is rejected; enabling switch allows it
        var blocked = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.UpdateSettingsAsync(Obj($"{{\"implementationTarget\":\"external:fake\",\"expectedRevision\":{settings.Revision}}}"), _admin, default));
        Assert.Equal("external_disabled", blocked.Code);
        var saved = await _service.UpdateSettingsAsync(Obj($"{{\"enabled\":true,\"externalEnabled\":true,\"implementationTarget\":\"external:fake\",\"usageHistoryRetentionDays\":30,\"expectedRevision\":{settings.Revision}}}"), _admin, default);
        Assert.True(saved["settings"]!["externalEnabled"]!.GetValue<bool>());
        Assert.Equal(30, saved["settings"]!["usageHistoryRetentionDays"]!.GetValue<int>());
        Assert.Equal("external:fake", saved["settings"]!["implementationTarget"]!.GetValue<string>());
        var selectors = saved["selectors"]!;
        Assert.Single(selectors["externalTargets"]!.AsArray());
        // project policy resolves external target with limits/disclosure; no URLs or secrets exist in metadata
        var policy = await _service.GetProjectEffectivePolicyAsync("p_external", null, _admin, default);
        var target = policy["targets"]!["implementation"]!;
        Assert.Equal("external:fake", target["target"]!.GetValue<string>());
        Assert.Equal("fakedeepseek", target["provider"]!.GetValue<string>());
        Assert.Equal(512, target["limits"]!["maxOutputTokens"]!.GetValue<int>());
        Assert.True(target["disclosure"]!["leavesMachine"]!.GetValue<bool>());
        Assert.True(target["consentRequired"]!.GetValue<bool>());
        // disabling external switch succeeds even with the stored target unchanged
        var disabled = await _service.UpdateSettingsAsync(Obj($"{{\"enabled\":true,\"externalEnabled\":false,\"implementationTarget\":\"external:fake\",\"expectedRevision\":{LongOf(saved["settings"]!["revision"])}}}"), _admin, default);
        Assert.False(disabled["settings"]!["externalEnabled"]!.GetValue<bool>());
        var blockedResolve = await Assert.ThrowsAsync<DevelopmentApiException>(() => _service.GetProjectEffectivePolicyAsync("p_external", null, _admin, default));
        Assert.Equal("external_disabled", blockedResolve.Code);
        // reset restores defaults (external off, usage history on/365)
        var reset = await _service.ResetSettingsAsync(Obj($"{{\"expectedRevision\":{LongOf(disabled["settings"]!["revision"])}}}"), _admin, default);
        Assert.True(reset["settings"]!["usageHistoryEnabled"]!.GetValue<bool>());
        Assert.Equal(365, reset["settings"]!["usageHistoryRetentionDays"]!.GetValue<int>());
        Assert.False(reset["settings"]!["externalEnabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Phase15_RecordAttemptUsageSummarySyntheticLegacyAndBackfill()
    {
        await SeedPresetsAsync();
        await EnableAsync();
        var sid = GuidOf((await _service.OpenSessionAsync(Obj("{\"projectId\":\"p_usage\",\"clientId\":\"teacher\"}"), _admin, default))["session"]!["id"]);
        var tid = GuidOf((await _service.RegisterTaskAsync(Obj($"{{\"projectId\":\"p_usage\",\"sessionId\":\"{sid}\",\"kind\":\"implement\",\"objective\":\"Fix\",\"scope\":[\"inventory.py\"]}}"), null, _admin, null, default))["task"]!["id"]);
        var usage = Obj("{\"source\":\"worker_events\",\"input\":100,\"output\":50,\"reasoning\":10,\"cacheRead\":20,\"cacheWrite\":5,\"total\":150}");
        var att1 = await _service.RecordAttemptAsync(tid, Obj($"{{\"attemptNumber\":1,\"state\":\"completed\",\"processSuccess\":true,\"taskSuccess\":true,\"targetKind\":\"local\",\"targetAlias\":\"basalt-A\",\"provider\":\"local-gateway\",\"model\":\"basalt-A\",\"durationMs\":12,\"usage\":{usage.ToJsonString()}}}"), _admin, default);
        Assert.True(att1["created"]!.GetValue<bool>());
        Assert.True(att1["usageRecorded"]!.GetValue<bool>());
        Assert.NotNull(att1["usageRecordId"]);
        var summary = await _service.GetUsageSummaryAsync("p_usage", "all", null, null, null, null, null, null, null, false, _admin, default);
        Assert.Equal(150, summary["totals"]!["localStudent"]!["total"]!.GetValue<long>());
        Assert.Equal(1, summary["totals"]!["localStudent"]!["measuredAttempts"]!.GetValue<int>());
        Assert.Equal(150, summary["totals"]!["localStudent"]!["total"]!.GetValue<long>());
        Assert.Equal("UTC", summary["timezone"]!.GetValue<string>());
        // synthetic attempt excluded from real totals and visible in synthetic block
        var tid2 = GuidOf((await _service.RegisterTaskAsync(Obj($"{{\"projectId\":\"p_usage\",\"sessionId\":\"{sid}\",\"kind\":\"implement\",\"objective\":\"Fix2\",\"scope\":[\"inventory.py\"]}}"), null, _admin, null, default))["task"]!["id"]);
        await _service.RecordAttemptAsync(tid2, Obj($"{{\"attemptNumber\":1,\"state\":\"completed\",\"synthetic\":true,\"usage\":{{\"source\":\"worker_events\",\"input\":1000,\"output\":1000,\"total\":2000}}}}"), _admin, default);
        var s2 = await _service.GetUsageSummaryAsync("p_usage", "all", null, null, null, null, null, null, null, false, _admin, default);
        Assert.Equal(150, s2["totals"]!["localStudent"]!["total"]!.GetValue<long>());
        Assert.Equal(1, s2["synthetic"]!["usageRecords"]!.GetValue<int>());
        Assert.Equal(2000, s2["synthetic"]!["localStudent"]!["total"]!.GetValue<long>());
        // legacy task summary only -> backfill creates partial record excluded from verified totals, idempotently
        var tid3 = GuidOf((await _service.RegisterTaskAsync(Obj($"{{\"projectId\":\"p_usage\",\"sessionId\":\"{sid}\",\"kind\":\"implement\",\"objective\":\"Legacy\",\"scope\":[\"inventory.py\"]}}"), null, _admin, null, default))["task"]!["id"]);
        var task3 = await _context.DevelopmentTasks.FirstAsync(t => t.Id == tid3);
        task3.UsageJson = "{\"source\":\"worker_events\",\"input\":300,\"output\":100,\"total\":400}";
        await _context.SaveChangesAsync();
        var bf = await _service.BackfillUsageAsync(new JsonObject { ["projectId"] = "p_usage" }, _admin, default);
        Assert.Equal(1, bf["legacyPartial"]!.GetValue<int>());
        var bf2 = await _service.BackfillUsageAsync(new JsonObject { ["projectId"] = "p_usage" }, _admin, default);
        Assert.Equal(0, bf2["created"]!.GetValue<int>());
        var s3 = await _service.GetUsageSummaryAsync("p_usage", "all", null, null, null, null, null, null, null, false, _admin, default);
        Assert.Equal(150, s3["totals"]!["localStudent"]!["total"]!.GetValue<long>());
        Assert.Equal(1, s3["totals"]!["unverified"]!["legacyPartial"]!.GetValue<int>());
        Assert.Equal(400, s3["totals"]!["unverified"]!["legacyPartialTokens"]!.GetValue<long>());
    }
}
