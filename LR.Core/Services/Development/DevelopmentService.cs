using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Models;

namespace LR.Core.Services.Development;

/// <summary>
/// Durable Phase 1 Guided Development ledger, policy resolution, leases, credentials and task
/// controls. Stores only sanitized summaries/metadata; artifacts stay on the local bridge.
/// </summary>
public sealed partial class DevelopmentService
{
    private static readonly SemaphoreSlim LeaseGate = new(1, 1);
    private static readonly SemaphoreSlim TaskGate = new(1, 1);
    private static readonly Regex ProjectIdRx = new(@"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}$", RegexOptions.Compiled);
    private static readonly Regex CheckIdRx = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex LeaseKeyRx = new(@"^[a-z]+:[A-Za-z0-9][A-Za-z0-9_.:/ -]{0,220}$", RegexOptions.Compiled);

    private static readonly Dictionary<string, string[]> AllowedTransitions = new()
    {
        ["queued"] = ["preparing", "blocked", "cancelled", "cancelling", "failed", "paused", "interrupted"],
        ["preparing"] = ["running", "awaiting_review", "blocked", "paused", "cancelling", "failed", "interrupted", "conflict"],
        ["running"] = ["validating", "awaiting_review", "blocked", "paused", "cancelling", "failed", "interrupted", "conflict"],
        ["validating"] = ["awaiting_review", "applying", "completed", "blocked", "paused", "cancelling", "failed", "interrupted", "conflict"],
        ["awaiting_review"] = ["applying", "preparing", "validating", "blocked", "paused", "cancelling", "failed", "interrupted", "conflict"],
        ["applying"] = ["completed", "conflict", "failed", "paused", "cancelling"],
        ["blocked"] = ["preparing", "paused", "cancelling", "failed", "interrupted", "conflict"],
        ["paused"] = ["queued", "preparing", "running", "awaiting_review", "cancelling", "failed", "interrupted", "conflict"],
        ["cancelling"] = ["cancelled", "failed", "interrupted"],
        ["cancelled"] = [],
        ["failed"] = ["preparing", "blocked"],
        ["interrupted"] = ["preparing", "cancelled", "failed"],
        ["conflict"] = ["preparing", "cancelled", "failed"],
        ["completed"] = []
    };

    private readonly LRDbContext _db;
    private readonly DevelopmentAdminTokenStore _adminTokens;

    public DevelopmentService(LRDbContext db, DevelopmentAdminTokenStore adminTokens)
    {
        _db = db;
        _adminTokens = adminTokens;
    }

    // ==================== AUTH ====================

    public async Task<DevelopmentPrincipal?> AuthenticateAsync(string? authorizationHeader, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
            return null;
        var header = authorizationHeader.Trim();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = header[7..].Trim();
        if (token.Length == 0)
            return null;
        if (_adminTokens.Verify(token))
            return new DevelopmentPrincipal(true, null, null, "admin");
        var hash = DevelopmentRedactor.HashToken(token);
        var cred = await _db.DevelopmentCredentials.FirstOrDefaultAsync(c => c.TokenHash == hash, ct);
        if (cred is null || !cred.Enabled || cred.RevokedAt is not null)
            return null;
        if (cred.ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow)
            return null;
        if (!cred.Scopes.Split(',', StringSplitOptions.TrimEntries).Contains("bridge"))
            return null;
        if (cred.LastUsedAt is null || DateTimeOffset.UtcNow - cred.LastUsedAt > TimeSpan.FromSeconds(60))
        {
            cred.LastUsedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        return new DevelopmentPrincipal(false, cred.Id, cred.ProjectId, "bridge");
    }

    public static string RequireProjectId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !ProjectIdRx.IsMatch(value.Trim()))
            throw new DevelopmentApiException(400, "invalid_project_id", "projectId must be an opaque project identifier");
        return value.Trim();
    }

    // ==================== SETTINGS / SELECTORS ====================

    public async Task<DevelopmentSettings> GetSettingsAsync(CancellationToken ct = default)
    {
        var settings = await _db.DevelopmentSettings.FirstOrDefaultAsync(s => s.Id == 1, ct);
        if (settings is null)
        {
            settings = new DevelopmentSettings { Id = 1, RouterId = Guid.NewGuid().ToString("N") };
            _db.DevelopmentSettings.Add(settings);
            await _db.SaveChangesAsync(ct);
        }
        else if (string.IsNullOrWhiteSpace(settings.RouterId))
        {
            settings.RouterId = Guid.NewGuid().ToString("N");
            await _db.SaveChangesAsync(ct);
        }
        return settings;
    }

    public JsonObject SettingsToJson(DevelopmentSettings s)
    {
        return new JsonObject
        {
            ["enabled"] = s.Enabled,
            ["defaultMode"] = s.DefaultMode,
            ["defaultQuality"] = s.DefaultQuality,
            ["defaultTeacherEffort"] = s.DefaultTeacherEffort,
            ["implementationPreset"] = s.ImplementationPreset,
            ["fastPreset"] = s.FastPreset,
            ["reviewPreset"] = s.ReviewPreset,
            ["implementationTarget"] = s.ImplementationTarget,
            ["fastTarget"] = s.FastTarget,
            ["reviewTarget"] = s.ReviewTarget,
            ["externalEnabled"] = s.ExternalEnabled,
            ["usageHistoryEnabled"] = s.UsageHistoryEnabled,
            ["usageHistoryRetentionDays"] = s.UsageHistoryRetentionDays,
            ["integration"] = s.Integration,
            ["maxAttempts"] = s.MaxAttempts,
            ["taskDeadlineSeconds"] = s.TaskDeadlineSeconds,
            ["coldStartAllowanceSeconds"] = s.ColdStartAllowanceSeconds,
            ["reportLimitBytes"] = s.ReportLimitBytes,
            ["reviewTriggers"] = string.IsNullOrWhiteSpace(s.ReviewTriggersJson) ? null : DevelopmentJson.ParseNode(s.ReviewTriggersJson),
            ["requireReviewBeforeApply"] = s.RequireReviewBeforeApply,
            ["reportBatchRoutine"] = s.ReportBatchRoutine,
            ["escalateRepeatedFailures"] = s.EscalateRepeatedFailures,
            ["evidenceRetentionDays"] = s.EvidenceRetentionDays,
            ["allowLanAdmin"] = s.AllowLanAdmin,
            ["revision"] = s.Revision,
            ["updatedAt"] = s.UpdatedAt.ToString("O")
        };
    }

    public async Task<JsonObject> GetSelectorsAsync(Func<Guid, bool>? isAgentOnline, CancellationToken ct)
    {
        var servers = await _db.ServerInstances.AsNoTracking().ToListAsync(ct);
        var presets = await _db.ModelPresets.AsNoTracking().ToListAsync(ct);
        var serverMap = servers.ToDictionary(s => s.Id);
        var rows = new List<JsonObject>();
        foreach (var preset in presets.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!serverMap.TryGetValue(preset.ServerInstanceId, out var server))
                continue;
            if (!IsCompatibleTextEngine(server.Engine))
                continue;
            var (available, reason, loaded, coldStart) = EvaluatePresetAvailability(preset, server, isAgentOnline);
            var ctx = preset.ContextSize ?? preset.GgufContextLength ?? 32768;
            var output = Math.Min(65536, Math.Max(2048, ctx / 4));
            rows.Add(new JsonObject
            {
                ["name"] = preset.Name,
                ["presetId"] = preset.Id,
                ["serverId"] = server.Id,
                ["serverName"] = server.Name,
                ["engine"] = server.Engine.ToString(),
                ["available"] = available,
                ["loaded"] = loaded,
                ["coldStartRequired"] = coldStart,
                ["unavailableReason"] = reason,
                ["serverStatus"] = server.Status.ToString(),
                ["serverEnabled"] = server.IsEnabled,
                ["contextSize"] = ctx,
                ["outputLimit"] = output,
                ["modelAvailable"] = preset.IsModelAvailable,
                ["modelUnavailableReason"] = preset.ModelUnavailableReason,
                ["lastHealthProbe"] = preset.ModelAvailabilityCheckedAt?.ToString("O"),
                ["recommended"] = server.Engine == ServerEngine.Basalt && preset.Name == "basalt-Agent-Venus-35B-A3B-NVFP4",
                ["basalt"] = server.Engine == ServerEngine.Basalt
            });
        }
        var modes = new JsonArray
        {
            new JsonObject { ["id"] = "teacher-led", ["label"] = "Teacher-led", ["available"] = true, ["reason"] = null },
            new JsonObject { ["id"] = "router-led", ["label"] = "Router-led", ["available"] = false, ["reason"] = "Unavailable in Phase 1.5; planned for Phase 2" },
            new JsonObject { ["id"] = "local-led", ["label"] = "Local-led", ["available"] = false, ["reason"] = "Unavailable in Phase 1.5; planned for Phase 3" }
        };
        var qualities = new JsonArray();
        foreach (var q in DevelopmentPolicy.Qualities)
            qualities.Add(q);
        var integrations = new JsonArray();
        foreach (var i in DevelopmentPolicy.Integrations)
            integrations.Add(i);
        var triggers = new JsonArray();
        foreach (var t in DevelopmentPolicy.ReviewTriggers)
            triggers.Add(t);
        var presetsArr = new JsonArray();
        foreach (var row in rows)
            presetsArr.Add(row);
        var settings = await GetSettingsAsync(ct);
        var external = await ListExternalTargetsArrayAsync(ct);
        return new JsonObject
        {
            ["presets"] = presetsArr,
            ["externalTargets"] = external,
            ["externalEnabled"] = settings.ExternalEnabled,
            ["preferredPreset"] = "basalt-Agent-Venus-35B-A3B-NVFP4",
            ["modes"] = modes,
            ["qualities"] = qualities,
            ["integrations"] = integrations,
            ["reviewTriggers"] = triggers,
            ["checkedAt"] = DateTimeOffset.UtcNow.ToString("O")
        };
    }

    private static bool IsCompatibleTextEngine(ServerEngine engine) =>
        engine is ServerEngine.LlamaCpp or ServerEngine.Strata or ServerEngine.Vllm
            or ServerEngine.TensorFold or ServerEngine.Transformers or ServerEngine.Basalt;

    private static (bool Available, string? Reason, bool Loaded, bool ColdStartRequired) EvaluatePresetAvailability(
        ModelPreset preset, ServerInstance server, Func<Guid, bool>? isAgentOnline)
    {
        if (!server.IsEnabled)
            return (false, "server is disabled", false, false);
        if (!preset.IsModelAvailable)
            return (false, preset.ModelUnavailableReason ?? "model path unavailable", false, false);
        if (server.AgentId is { } aid && isAgentOnline is not null && !isAgentOnline(aid))
            return (false, "node offline", false, false);
        if (server.Status == ServerStatus.Error)
            return (false, "server is in error", false, false);
        if (server.Status == ServerStatus.Running && !server.IsHealthy)
            return (false, "server is running but unhealthy", false, false);
        var loaded = server.Status == ServerStatus.Running && server.ActivePresetId == preset.Id;
        if (loaded)
            return (true, null, true, false);
        if (server.Status == ServerStatus.Running && server.ActivePresetId != preset.Id)
            return (true, "server is running another preset; cold start would swap it", false, true);
        return (true, null, false, true);
    }

    public async Task<Dictionary<string, JsonObject>> GetPresetMetadataAsync(Func<Guid, bool>? isAgentOnline, CancellationToken ct)
    {
        var selectors = await GetSelectorsAsync(isAgentOnline, ct);
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (selectors["presets"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonObject obj && obj["name"] is JsonValue nv && nv.TryGetValue<string>(out var name))
                    result[name] = (JsonObject)obj.DeepClone();
            }
        }
        return result;
    }

    public async Task<(JsonObject Settings, JsonObject Selectors, JsonObject EffectiveGlobal)> GetSettingsResponseAsync(
        Func<Guid, bool>? isAgentOnline, CancellationToken ct)
    {
        var s = await GetSettingsAsync(ct);
        var selectors = await GetSelectorsAsync(isAgentOnline, ct);
        var meta = await GetPresetMetadataAsync(isAgentOnline, ct);
        var externalMap = await GetExternalTargetsMapAsync(ct);
        var layer = DevelopmentPolicy.GlobalSettingsToLayer(SettingsToJson(s));
        JsonObject? effective = null;
        try
        {
            var availableNames = meta.Keys.ToHashSet(StringComparer.Ordinal);
            effective = DevelopmentPolicy.Resolve(layer, null, null, null, featureEnabled: true, availablePresets: availableNames, presetMetadata: BuildMetaForPolicy(meta, layer), requirePreset: false, externalTargets: externalMap, externalEnabled: s.ExternalEnabled);
        }
        catch (DevelopmentApiException ex)
        {
            effective = new JsonObject { ["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message } };
        }
        return (SettingsToJson(s), selectors, effective ?? new JsonObject());
    }

    private static JsonObject BuildMetaForPolicy(Dictionary<string, JsonObject> meta, JsonObject layer)
    {
        JsonObject Lookup(string? name) =>
            name is not null && meta.TryGetValue(name, out var m) ? (JsonObject)m.DeepClone() : new JsonObject();
        static string? FromTarget(string? target) =>
            target is not null && target.StartsWith("local:", StringComparison.Ordinal) ? target[6..] : null;
        string? impl = FromTarget(layer["implementationTarget"]?.GetValue<string?>())
            ?? layer["implementationPreset"]?.GetValue<string?>() ?? "basalt-Agent-Venus-35B-A3B-NVFP4";
        string? fast = FromTarget(layer["fastTarget"]?.GetValue<string?>())
            ?? layer["fastPreset"]?.GetValue<string?>() ?? impl;
        string? rev = FromTarget(layer["reviewTarget"]?.GetValue<string?>())
            ?? layer["reviewPreset"]?.GetValue<string?>() ?? impl;
        var result = new JsonObject
        {
            ["implementationPresetMeta"] = Lookup(impl),
            ["fastPresetMeta"] = Lookup(fast),
            ["reviewPresetMeta"] = Lookup(rev)
        };
        foreach (var kv in meta)
            if (!result.ContainsKey(kv.Key))
                result[kv.Key] = kv.Value.DeepClone();
        return result;
    }

    public async Task<JsonObject> UpdateSettingsAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "dashboard settings require local administration");
        long? expectedRevision = body["expectedRevision"] is JsonValue ev && ev.TryGetValue<long>(out var er) ? er : null;
        var validated = DevelopmentPolicy.ValidateGlobalUpdate(body);
        var s = await GetSettingsAsync(ct);
        if (expectedRevision is { } exp && exp != s.Revision)
            throw new DevelopmentApiException(409, "stale_revision", $"settings revision is {s.Revision}, not {exp}");

        // Validate selectors/presets/targets before saving.
        var meta = await GetPresetMetadataAsync(null, ct);
        var externalMap = await GetExternalTargetsMapAsync(ct);
        string? newImpl = s.ImplementationPreset;
        if (validated.TryGetPropertyValue("implementationPreset", out var implNode))
            newImpl = implNode?.GetValue<string?>();
        string? newFast = s.FastPreset;
        if (validated.TryGetPropertyValue("fastPreset", out var fastNode0))
            newFast = fastNode0?.GetValue<string?>();
        string? newReview = s.ReviewPreset;
        if (validated.TryGetPropertyValue("reviewPreset", out var revNode0))
            newReview = revNode0?.GetValue<string?>();
        string? newImplTarget = s.ImplementationTarget;
        if (validated.TryGetPropertyValue("implementationTarget", out var implTargetNode))
            newImplTarget = implTargetNode?.GetValue<string?>();
        string? newFastTarget = s.FastTarget;
        if (validated.TryGetPropertyValue("fastTarget", out var fastTargetNode))
            newFastTarget = fastTargetNode?.GetValue<string?>();
        string? newReviewTarget = s.ReviewTarget;
        if (validated.TryGetPropertyValue("reviewTarget", out var reviewTargetNode))
            newReviewTarget = reviewTargetNode?.GetValue<string?>();
        bool newEnabled = validated.TryGetPropertyValue("enabled", out var enNode) && enNode is not null
            ? enNode.GetValue<bool>()
            : s.Enabled;
        bool newExternalEnabled = validated.TryGetPropertyValue("externalEnabled", out var extNode) && extNode is not null
            ? extNode.GetValue<bool>()
            : s.ExternalEnabled;
        if (validated.TryGetPropertyValue("implementationPreset", out implNode) && newImpl is not null && !meta.ContainsKey(newImpl))
            throw new DevelopmentApiException(422, "preset_unavailable", $"implementation preset '{newImpl}' is not configured on this router");
        if (validated.TryGetPropertyValue("fastPreset", out var fastNode) && newFast is not null && !meta.ContainsKey(newFast))
            throw new DevelopmentApiException(422, "preset_unavailable", $"fast preset '{newFast}' is not configured on this router");
        if (validated.TryGetPropertyValue("reviewPreset", out var revNode) && newReview is not null && !meta.ContainsKey(newReview))
            throw new DevelopmentApiException(422, "preset_unavailable", $"review preset '{newReview}' is not configured on this router");
        void ValidateChosenTarget(string field, string? oldValue, string? newValue)
        {
            if (!validated.ContainsKey(field) || string.IsNullOrWhiteSpace(newValue))
                return;
            if (string.Equals(oldValue ?? null, newValue, StringComparison.Ordinal))
                return; // unchanged stored target must not block unrelated updates (e.g. disabling external)
            ValidateTargetSetting(field, newValue, meta, externalMap, newExternalEnabled);
        }
        ValidateChosenTarget("implementationTarget", s.ImplementationTarget, newImplTarget);
        ValidateChosenTarget("fastTarget", s.FastTarget, newFastTarget);
        ValidateChosenTarget("reviewTarget", s.ReviewTarget, newReviewTarget);
        if (newEnabled && string.IsNullOrWhiteSpace(newImpl) && string.IsNullOrWhiteSpace(newImplTarget))
            throw new DevelopmentApiException(422, "implementation_preset_required", "select an implementation preset or target before enabling Guided Development");
        if (newEnabled && !string.IsNullOrWhiteSpace(newImpl) && !meta.ContainsKey(newImpl!))
            throw new DevelopmentApiException(422, "preset_unavailable", $"implementation preset '{newImpl}' is not configured on this router");

        foreach (var kv in validated)
        {
            var key = kv.Key;
            var val = kv.Value;
            switch (key)
            {
                case "enabled": s.Enabled = val!.GetValue<bool>(); break;
                case "defaultMode": s.DefaultMode = val!.GetValue<string>(); break;
                case "defaultQuality": s.DefaultQuality = val!.GetValue<string>(); break;
                case "defaultTeacherEffort": s.DefaultTeacherEffort = val!.GetValue<string>(); break;
                case "implementationPreset": s.ImplementationPreset = val?.GetValue<string>(); break;
                case "fastPreset": s.FastPreset = val?.GetValue<string>(); break;
                case "reviewPreset": s.ReviewPreset = val?.GetValue<string>(); break;
                case "implementationTarget": s.ImplementationTarget = val?.GetValue<string>(); break;
                case "fastTarget": s.FastTarget = val?.GetValue<string>(); break;
                case "reviewTarget": s.ReviewTarget = val?.GetValue<string>(); break;
                case "externalEnabled": s.ExternalEnabled = val!.GetValue<bool>(); break;
                case "usageHistoryEnabled": s.UsageHistoryEnabled = val!.GetValue<bool>(); break;
                case "usageHistoryRetentionDays": s.UsageHistoryRetentionDays = val!.GetValue<int>(); break;
                case "integration": s.Integration = val!.GetValue<string>(); break;
                case "maxAttempts": s.MaxAttempts = val!.GetValue<int>(); break;
                case "taskDeadlineSeconds": s.TaskDeadlineSeconds = val!.GetValue<int>(); break;
                case "coldStartAllowanceSeconds": s.ColdStartAllowanceSeconds = val!.GetValue<int>(); break;
                case "reportLimitBytes": s.ReportLimitBytes = val!.GetValue<int>(); break;
                case "reviewTriggers": s.ReviewTriggersJson = val is JsonArray ? val.ToJsonString() : null; break;
                case "requireReviewBeforeApply": s.RequireReviewBeforeApply = val?.GetValue<bool>(); break;
                case "reportBatchRoutine": s.ReportBatchRoutine = val?.GetValue<bool>(); break;
                case "escalateRepeatedFailures": s.EscalateRepeatedFailures = val?.GetValue<int>(); break;
                case "evidenceRetentionDays": s.EvidenceRetentionDays = val!.GetValue<int>(); break;
                case "allowLanAdmin": s.AllowLanAdmin = val!.GetValue<bool>(); break;
            }
        }
        s.Revision++;
        s.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        var (settings, selectors, effective) = await GetSettingsResponseAsync(null, ct);
        return new JsonObject { ["settings"] = settings, ["selectors"] = selectors, ["effectiveGlobalPolicy"] = effective };
    }

    public async Task<JsonObject> ResetSettingsAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "dashboard settings require local administration");
        long? expectedRevision = body["expectedRevision"] is JsonValue ev && ev.TryGetValue<long>(out var er) ? er : null;
        var s = await GetSettingsAsync(ct);
        if (expectedRevision is { } exp && exp != s.Revision)
            throw new DevelopmentApiException(409, "stale_revision", $"settings revision is {s.Revision}, not {exp}");
        var fresh = new DevelopmentSettings { Id = 1 };
        s.Enabled = fresh.Enabled;
        s.DefaultMode = fresh.DefaultMode;
        s.DefaultQuality = fresh.DefaultQuality;
        s.DefaultTeacherEffort = fresh.DefaultTeacherEffort;
        s.ImplementationPreset = fresh.ImplementationPreset;
        s.FastPreset = fresh.FastPreset;
        s.ReviewPreset = fresh.ReviewPreset;
        s.ImplementationTarget = fresh.ImplementationTarget;
        s.FastTarget = fresh.FastTarget;
        s.ReviewTarget = fresh.ReviewTarget;
        s.ExternalEnabled = fresh.ExternalEnabled;
        s.UsageHistoryEnabled = fresh.UsageHistoryEnabled;
        s.UsageHistoryRetentionDays = fresh.UsageHistoryRetentionDays;
        s.Integration = fresh.Integration;
        s.MaxAttempts = fresh.MaxAttempts;
        s.TaskDeadlineSeconds = fresh.TaskDeadlineSeconds;
        s.ColdStartAllowanceSeconds = fresh.ColdStartAllowanceSeconds;
        s.ReportLimitBytes = fresh.ReportLimitBytes;
        s.ReviewTriggersJson = fresh.ReviewTriggersJson;
        s.RequireReviewBeforeApply = fresh.RequireReviewBeforeApply;
        s.ReportBatchRoutine = fresh.ReportBatchRoutine;
        s.EscalateRepeatedFailures = fresh.EscalateRepeatedFailures;
        s.EvidenceRetentionDays = fresh.EvidenceRetentionDays;
        s.AllowLanAdmin = fresh.AllowLanAdmin;
        s.Revision++;
        s.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        var (settings, selectors, effective) = await GetSettingsResponseAsync(null, ct);
        return new JsonObject { ["settings"] = settings, ["selectors"] = selectors, ["effectiveGlobalPolicy"] = effective };
    }

    // ==================== PROJECT PREFERENCES ====================

    public async Task<JsonObject> GetProjectEffectivePolicyAsync(string projectId, Func<Guid, bool>? isAgentOnline, DevelopmentPrincipal auth, CancellationToken ct)
    {
        projectId = RequireProjectId(projectId);
        if (!auth.CanAccessProject(projectId))
            throw new DevelopmentApiException(403, "project_scope_denied", "bridge credential is not scoped to this project");
        var result = await ResolvePolicyAsync(projectId, null, null, isAgentOnline, ct, requirePreset: false);
        return result.Policy;
    }

    public async Task<JsonObject> ListProjectPreferencesAsync(string? query, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "project preferences require local administration");
        var rows = (await _db.DevelopmentProjectPreferences.AsNoTracking().ToListAsync(ct))
            .OrderByDescending(p => p.UpdatedAt).Take(200).ToList();
        var arr = new JsonArray();
        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(query) &&
                !row.ProjectId.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !(row.ProjectAlias ?? "").Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            arr.Add(new JsonObject
            {
                ["projectId"] = row.ProjectId,
                ["projectAlias"] = row.ProjectAlias,
                ["overrides"] = DevelopmentJson.ParseObject(row.OverridesJson),
                ["revision"] = row.Revision,
                ["createdAt"] = row.CreatedAt.ToString("O"),
                ["updatedAt"] = row.UpdatedAt.ToString("O")
            });
        }
        return new JsonObject { ["projects"] = arr, ["count"] = arr.Count };
    }

    public async Task<JsonObject> GetProjectPreferencesAsync(string projectId, CancellationToken ct)
    {
        projectId = RequireProjectId(projectId);
        var row = await _db.DevelopmentProjectPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.ProjectId == projectId, ct);
        if (row is null)
        {
            return new JsonObject
            {
                ["projectId"] = projectId,
                ["projectAlias"] = null,
                ["overrides"] = new JsonObject(),
                ["revision"] = 0,
                ["updatedAt"] = null
            };
        }
        return new JsonObject
        {
            ["projectId"] = row.ProjectId,
            ["projectAlias"] = row.ProjectAlias,
            ["overrides"] = DevelopmentJson.ParseObject(row.OverridesJson),
            ["revision"] = row.Revision,
            ["updatedAt"] = row.UpdatedAt.ToString("O")
        };
    }

    public async Task<JsonObject> UpdateProjectPreferencesAsync(string projectId, JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "project preferences require local administration");
        projectId = RequireProjectId(projectId);
        long? expectedRevision = body["expectedRevision"] is JsonValue ev && ev.TryGetValue<long>(out var er) ? er : null;
        var overrides = DevelopmentPolicy.ValidateOverrides(body["overrides"], "project");
        if (expectedRevision is null)
            throw new DevelopmentApiException(400, "revision_required", "expectedRevision is required");
        var alias = body["projectAlias"]?.GetValue<string?>();
        if (alias is not null)
        {
            alias = alias.Trim();
            if (alias.Length > 160 || alias.Any(c => c < 32))
                throw new DevelopmentApiException(400, "invalid_alias", "projectAlias must be a short printable string");
        }
        await TaskGate.WaitAsync(ct);
        try
        {
            var row = await _db.DevelopmentProjectPreferences.FirstOrDefaultAsync(p => p.ProjectId == projectId, ct);
            long current = row?.Revision ?? 0;
            if (expectedRevision.Value != current)
                throw new DevelopmentApiException(409, "stale_revision", $"project preferences revision is {current}, not {expectedRevision}");
            if (row is null)
            {
                row = new DevelopmentProjectPreferences { ProjectId = projectId, Revision = 0 };
                _db.DevelopmentProjectPreferences.Add(row);
            }
            row.ProjectAlias = alias ?? row.ProjectAlias;
            row.OverridesJson = overrides.ToJsonString();
            row.Revision++;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            if (row.CreatedAt == default) row.CreatedAt = row.UpdatedAt;
            await _db.SaveChangesAsync(ct);
            return await GetProjectPreferencesAsync(projectId, ct);
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> ResetProjectPreferencesAsync(string projectId, JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "project preferences require local administration");
        projectId = RequireProjectId(projectId);
        long? expectedRevision = body["expectedRevision"] is JsonValue ev && ev.TryGetValue<long>(out var er) ? er : null;
        await TaskGate.WaitAsync(ct);
        try
        {
            var row = await _db.DevelopmentProjectPreferences.FirstOrDefaultAsync(p => p.ProjectId == projectId, ct);
            long current = row?.Revision ?? 0;
            if (expectedRevision is { } rev && rev != current)
                throw new DevelopmentApiException(409, "stale_revision", $"project preferences revision is {current}, not {rev}");
            if (row is null)
                return await GetProjectPreferencesAsync(projectId, ct);
            row.OverridesJson = "{}";
            row.Revision++;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return await GetProjectPreferencesAsync(projectId, ct);
        }
        finally
        {
            TaskGate.Release();
        }
    }

    // ==================== POLICY BUILDING ====================

    private async Task<(JsonObject Policy, DevelopmentSettings Settings, JsonObject GlobalLayer, DevelopmentProjectPreferences? Prefs, JsonObject PresetMeta)>
        ResolvePolicyAsync(
            string projectId,
            JsonObject? sessionOverrides,
            JsonObject? taskOverrides,
            Func<Guid, bool>? isAgentOnline,
            CancellationToken ct,
            bool requirePreset,
            bool taskMustFitBaseLimits = false)
    {
        var settings = await GetSettingsAsync(ct);
        if (!settings.Enabled)
            throw new DevelopmentApiException(403, "feature_disabled", "Guided Development is disabled on this router; enable it from local dashboard settings first");
        var prefs = await _db.DevelopmentProjectPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.ProjectId == projectId, ct);
        var globalLayer = DevelopmentPolicy.GlobalSettingsToLayer(SettingsToJson(settings));
        var projectOverrides = DevelopmentJson.ParseObject(prefs?.OverridesJson);
        var meta = await GetPresetMetadataAsync(isAgentOnline, ct);
        var externalMap = await GetExternalTargetsMapAsync(ct);
        var availableNames = meta.Keys.ToHashSet(StringComparer.Ordinal);
        var sessionObj = DevelopmentPolicy.ValidateOverrides(sessionOverrides, "session");
        var taskObj = DevelopmentPolicy.ValidateOverrides(taskOverrides, "task");

        // Pre-check task overrides against the upper policy ceilings (task may tighten, not loosen).
        if (taskMustFitBaseLimits && taskObj.Count > 0)
        {
            var basePolicy = DevelopmentPolicy.Resolve(globalLayer, projectOverrides, sessionObj, null, true, availableNames, BuildMetaForPolicy(meta, MergeLayers(globalLayer, projectOverrides, sessionObj, null)), requirePreset, externalMap, settings.ExternalEnabled);
            static int IntOf(JsonNode? n) => n is JsonValue v ? v.GetValue<int>() : 0;
            if (taskObj.ContainsKey("maxAttempts") && IntOf(taskObj["maxAttempts"]) > IntOf(basePolicy["maxAttempts"]))
                throw new DevelopmentApiException(422, "attempt_ceiling_exceeded", $"requested maxAttempts {IntOf(taskObj["maxAttempts"])} exceeds effective policy cap {IntOf(basePolicy["maxAttempts"])}");
            if (taskObj.ContainsKey("taskDeadlineSeconds") && IntOf(taskObj["taskDeadlineSeconds"]) > IntOf(basePolicy["taskDeadlineSeconds"]))
                throw new DevelopmentApiException(422, "ceiling_exceeded", $"requested taskDeadlineSeconds exceeds effective cap {IntOf(basePolicy["taskDeadlineSeconds"])}");
            if (taskObj.ContainsKey("reportLimitBytes") && IntOf(taskObj["reportLimitBytes"]) > IntOf(basePolicy["reportLimitBytes"]))
                throw new DevelopmentApiException(422, "ceiling_exceeded", $"requested reportLimitBytes exceeds effective cap {IntOf(basePolicy["reportLimitBytes"])}");
        }

        var mergedLayer = MergeLayers(globalLayer, projectOverrides, sessionObj, taskObj);
        var policy = DevelopmentPolicy.Resolve(
            globalLayer,
            projectOverrides,
            sessionObj,
            taskObj,
            true,
            availableNames,
            BuildMetaForPolicy(meta, mergedLayer),
            requirePreset,
            externalMap,
            settings.ExternalEnabled);
        var requiredPreset = policy["implementationPreset"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(requiredPreset) && !meta.ContainsKey(requiredPreset))
            throw new DevelopmentApiException(422, "preset_unavailable", $"implementation preset '{requiredPreset}' is not configured on this router");
        return (policy, settings, globalLayer, prefs, BuildMetaForPolicy(meta, mergedLayer));
    }

    private static JsonObject MergeLayers(JsonObject global, JsonObject? project, JsonObject? session, JsonObject? task)
    {
        var merged = new JsonObject();
        foreach (var layer in new[] { global, project, session, task })
        {
            if (layer is null) continue;
            foreach (var kv in layer)
                merged[kv.Key] = kv.Value?.DeepClone();
        }
        return merged;
    }

    // ==================== SESSIONS ====================

    public async Task<JsonObject> OpenSessionAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var projectId = RequireProjectId(body["projectId"]?.GetValue<string>());
        if (!auth.CanAccessProject(projectId))
            throw new DevelopmentApiException(403, "project_scope_denied", "bridge credential is not scoped to this project");
        var clientId = (body["clientId"]?.GetValue<string>() ?? "").Trim();
        if (clientId.Length == 0 || clientId.Length > 128 || clientId.Any(c => c < 32))
            throw new DevelopmentApiException(400, "invalid_client_id", "clientId is required (max 128 printable characters)");
        var alias = body["projectAlias"]?.GetValue<string?>();
        if (alias is not null)
        {
            alias = alias.Trim();
            if (alias.Length > 160 || alias.Any(c => c < 32))
                throw new DevelopmentApiException(400, "invalid_alias", "projectAlias is invalid");
        }
        var overrides = DevelopmentPolicy.ValidateOverrides(body["overrides"], "session");
        var idem = body["idempotencyKey"]?.GetValue<string?>();
        if (idem is not null && idem.Length > 128)
            throw new DevelopmentApiException(400, "invalid_idempotency_key", "idempotencyKey is too long");
        await TaskGate.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrEmpty(idem))
            {
                var existing = await _db.DevelopmentSessions.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.ClientId == clientId && s.ProjectId == projectId && s.IdempotencyKey == idem, ct);
                if (existing is not null)
                {
                    var existingPolicy = await ResolvePolicyAsync(projectId, DevelopmentJson.ParseObject(existing.OverridesJson), null, null, ct, requirePreset: true);
                    return new JsonObject { ["session"] = SessionToJson(existing), ["effectivePolicy"] = existingPolicy.Policy, ["created"] = false };
                }
            }
            var (policy, _, _, _, _) = await ResolvePolicyAsync(projectId, overrides, null, null, ct, requirePreset: true);
            var session = new DevelopmentSession
            {
                ClientId = clientId,
                ProjectId = projectId,
                ProjectAlias = alias,
                State = "active",
                OverridesJson = overrides.ToJsonString(),
                Revision = 1,
                IdempotencyKey = string.IsNullOrEmpty(idem) ? null : idem
            };
            _db.DevelopmentSessions.Add(session);
            // Dashboard "Projects" view lists opaque project ids/aliases only; upsert alias here so a
            // newly activated project appears without requiring separate admin setup.
            var prefRow = await _db.DevelopmentProjectPreferences.FirstOrDefaultAsync(p => p.ProjectId == projectId, ct);
            if (prefRow is null)
            {
                _db.DevelopmentProjectPreferences.Add(new DevelopmentProjectPreferences
                {
                    ProjectId = projectId,
                    ProjectAlias = alias,
                    OverridesJson = "{}",
                    Revision = 1
                });
            }
            else if (!string.IsNullOrWhiteSpace(alias) && prefRow.ProjectAlias != alias)
            {
                prefRow.ProjectAlias = alias;
                prefRow.Revision++;
                prefRow.UpdatedAt = DateTimeOffset.UtcNow;
            }
            await _db.SaveChangesAsync(ct);
            return new JsonObject { ["session"] = SessionToJson(session), ["effectivePolicy"] = policy, ["created"] = true };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public JsonObject SessionToJson(DevelopmentSession s) => new()
    {
        ["id"] = s.Id,
        ["clientId"] = s.ClientId,
        ["projectId"] = s.ProjectId,
        ["projectAlias"] = s.ProjectAlias,
        ["state"] = s.State,
        ["overrides"] = DevelopmentJson.ParseObject(s.OverridesJson),
        ["revision"] = s.Revision,
        ["createdAt"] = s.CreatedAt.ToString("O"),
        ["updatedAt"] = s.UpdatedAt.ToString("O"),
        ["closedAt"] = s.ClosedAt?.ToString("O")
    };

    public async Task<JsonObject> GetSessionAsync(Guid id, DevelopmentPrincipal auth, Func<Guid, bool>? isAgentOnline, CancellationToken ct)
    {
        var session = await _db.DevelopmentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (!auth.CanAccessProject(session.ProjectId))
            throw new DevelopmentApiException(404, "session_not_found", "session not found");
        var policy = await ResolvePolicyAsync(session.ProjectId, DevelopmentJson.ParseObject(session.OverridesJson), null, isAgentOnline, ct, requirePreset: true);
        var sessionTasks = await _db.DevelopmentTasks.AsNoTracking().Where(t => t.SessionId == session.Id).ToListAsync(ct);
        return new JsonObject
        {
            ["session"] = SessionToJson(session),
            ["effectivePolicy"] = policy.Policy,
            ["startingRevision"] = ComputeSessionStartingRevision(sessionTasks),
            ["goalFingerprint"] = ComputeSessionGoalFingerprint(sessionTasks),
            ["completionDate"] = (session.ClosedAt ?? session.CreatedAt).ToUniversalTime().ToString("O"),
            ["timezone"] = "UTC"
        };
    }

    public async Task<JsonObject> UpdateSessionAsync(Guid id, JsonObject body, DevelopmentPrincipal auth, Func<Guid, bool>? isAgentOnline, CancellationToken ct)
    {
        var session = await _db.DevelopmentSessions.FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (!auth.CanAccessProject(session.ProjectId))
            throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (session.State == "closed")
            throw new DevelopmentApiException(409, "session_closed", "session is closed");
        if (body["expectedRevision"] is not JsonValue ev || !ev.TryGetValue<long>(out var expected))
            throw new DevelopmentApiException(400, "revision_required", "expectedRevision is required");
        if (expected != session.Revision)
            throw new DevelopmentApiException(409, "stale_revision", $"session revision is {session.Revision}, not {expected}");
        var overrides = DevelopmentPolicy.ValidateOverrides(body["overrides"], "session");
        await ResolvePolicyAsync(session.ProjectId, overrides, null, isAgentOnline, ct, requirePreset: true);
        session.OverridesJson = overrides.ToJsonString();
        if (body["projectAlias"] is JsonValue av && av.TryGetValue<string>(out var alias))
            session.ProjectAlias = alias.Trim();
        session.Revision++;
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        var policy = await ResolvePolicyAsync(session.ProjectId, overrides, null, isAgentOnline, ct, requirePreset: true);
        return new JsonObject { ["session"] = SessionToJson(session), ["effectivePolicy"] = policy.Policy };
    }

    public async Task<JsonObject> SessionActionAsync(Guid id, string action, JsonObject body, DevelopmentPrincipal auth, Func<Guid, bool>? isAgentOnline, CancellationToken ct)
    {
        var session = await _db.DevelopmentSessions.FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (!auth.CanAccessProject(session.ProjectId))
            throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (body["expectedRevision"] is JsonValue ev && ev.TryGetValue<long>(out var expected) && expected != session.Revision)
            throw new DevelopmentApiException(409, "stale_revision", $"session revision is {session.Revision}, not {expected}");
        switch (action)
        {
            case "pause":
                if (session.State == "closed") throw new DevelopmentApiException(409, "session_closed", "session is closed");
                session.State = "paused";
                break;
            case "resume":
                if (session.State == "closed") throw new DevelopmentApiException(409, "session_closed", "session is closed");
                session.State = "active";
                break;
            case "close" or "off":
                session.State = "closed";
                session.ClosedAt = DateTimeOffset.UtcNow;
                break;
            default:
                throw new DevelopmentApiException(404, "unknown_action", $"unknown session action '{action}'");
        }
        session.Revision++;
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        JsonObject? policy = null;
        if (session.State != "closed")
        {
            try { policy = (await ResolvePolicyAsync(session.ProjectId, DevelopmentJson.ParseObject(session.OverridesJson), null, isAgentOnline, ct, requirePreset: true)).Policy; }
            catch (DevelopmentApiException) { policy = null; }
        }
        var result = new JsonObject { ["session"] = SessionToJson(session) };
        if (policy is not null) result["effectivePolicy"] = policy;
        return result;
    }

    // ==================== TASKS ====================

    public async Task<JsonObject> RegisterTaskAsync(JsonObject body, string? idempotencyHeader, DevelopmentPrincipal auth, Func<Guid, bool>? isAgentOnline, CancellationToken ct)
    {
        var projectId = RequireProjectId(body["projectId"]?.GetValue<string>());
        if (!auth.CanAccessProject(projectId))
            throw new DevelopmentApiException(403, "project_scope_denied", "bridge credential is not scoped to this project");
        if (body["sessionId"] is not JsonValue sv || !sv.TryGetValue<string>(out var sessionStr) || !Guid.TryParse(sessionStr, out var sessionId))
            throw new DevelopmentApiException(400, "session_required", "sessionId is required");
        var session = await _db.DevelopmentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (session.ProjectId != projectId)
            throw new DevelopmentApiException(403, "session_project_mismatch", "session does not belong to this project");
        if (session.State == "closed")
            throw new DevelopmentApiException(409, "session_closed", "session is closed; activate guided mode again");
        if (session.State == "paused")
            throw new DevelopmentApiException(409, "session_paused", "session is paused; resume before delegating new work");

        var kind = (body["kind"]?.GetValue<string>() ?? "implement").Trim().ToLowerInvariant();
        if (kind is not ("implement" or "inspect" or "review"))
            throw new DevelopmentApiException(400, "invalid_kind", "kind must be implement, inspect, or review");
        var objective = DevelopmentRedactor.Redact(body["objective"]?.GetValue<string>(), 4000).Trim();
        if (objective.Length == 0)
            throw new DevelopmentApiException(400, "objective_required", "objective is required");
        var scope = ReadStringList(body["scope"], 100, 256, "scope");
        if (kind == "implement" && scope.Count == 0)
            throw new DevelopmentApiException(400, "scope_required", "scope is required for implement tasks");
        foreach (var pattern in scope)
        {
            if (pattern.StartsWith('/') || pattern.StartsWith('\\') || pattern.Contains("..") || pattern.Contains('\\') || pattern.Any(c => c < 32))
                throw new DevelopmentApiException(400, "invalid_scope", $"scope pattern '{pattern}' is not a safe relative glob");
        }
        var constraints = ReadStringList(body["constraints"], 50, 2000, "constraints");
        var acceptance = ReadStringList(body["acceptance"], 50, 2000, "acceptance");
        var checkIds = ReadStringList(body["checks"], 50, 64, "checks");
        foreach (var cid in checkIds)
            if (!CheckIdRx.IsMatch(cid))
                throw new DevelopmentApiException(400, "invalid_check_id", $"invalid check id '{cid}'");
        var reviewRequested = body["review"]?.GetValue<string?>();
        if (reviewRequested is not null && reviewRequested.Length > 64)
            throw new DevelopmentApiException(400, "invalid_review", "review is too long");
        Guid? parentTaskId = null;
        if (body["parentTaskId"] is JsonValue pv && pv.TryGetValue<string>(out var pstr) && Guid.TryParse(pstr, out var pid))
        {
            var parent = await _db.DevelopmentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == pid && t.ProjectId == projectId, ct);
            if (parent is null) throw new DevelopmentApiException(404, "parent_task_not_found", "parent task not found in this project");
            parentTaskId = pid;
        }
        JsonObject taskOverrides = new();
        if (body["taskOverrides"] is JsonObject to)
            taskOverrides = DevelopmentPolicy.ValidateOverrides(to, "task");
        if (body["maxAttempts"] is JsonValue ma && ma.TryGetValue<int>(out var requestedAttempts))
        {
            taskOverrides["maxAttempts"] = requestedAttempts;
            taskOverrides = DevelopmentPolicy.ValidateOverrides(taskOverrides, "task");
        }
        if (body["quality"] is JsonValue qv && qv.TryGetValue<string>(out _))
            taskOverrides["quality"] = qv.DeepClone();
        if (body["mode"] is JsonValue mv && mv.TryGetValue<string>(out _))
            taskOverrides["mode"] = mv.DeepClone();
        var idem = idempotencyHeader ?? body["idempotencyKey"]?.GetValue<string?>() ?? body["clientRequestId"]?.GetValue<string?>();
        if (idem is not null && (idem.Length == 0 || idem.Length > 128))
            throw new DevelopmentApiException(400, "invalid_idempotency_key", "Idempotency-Key/idempotencyKey must be 1..128 chars");
        if (string.IsNullOrEmpty(idem)) idem = null;

        await TaskGate.WaitAsync(ct);
        try
        {
            if (idem is not null)
            {
                var existing = await _db.DevelopmentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.ProjectId == projectId && t.IdempotencyKey == idem, ct);
                if (existing is not null)
                {
                    return new JsonObject
                    {
                        ["task"] = TaskSummaryJson(existing),
                        ["taskDetail"] = await BuildTaskDetailAsync(existing, includeEvents: false, ct),
                        ["effectivePolicy"] = DevelopmentJson.ParseObject(existing.PolicySnapshotJson),
                        ["created"] = false
                    };
                }
            }
            var (policy, _, _, _, _) = await ResolvePolicyAsync(
                projectId,
                DevelopmentJson.ParseObject(session.OverridesJson),
                taskOverrides,
                isAgentOnline,
                ct,
                requirePreset: true,
                taskMustFitBaseLimits: true);

            var task = new DevelopmentTask
            {
                ProjectId = projectId,
                ProjectAlias = session.ProjectAlias,
                SessionId = session.Id,
                ParentTaskId = parentTaskId,
                Kind = kind,
                Objective = objective,
                ScopeJson = DevelopmentJson.Serialize(DevelopmentJson.StringArray(scope)),
                ConstraintsJson = DevelopmentJson.Serialize(DevelopmentJson.StringArray(constraints)),
                AcceptanceJson = DevelopmentJson.Serialize(DevelopmentJson.StringArray(acceptance)),
                CheckIdsJson = DevelopmentJson.Serialize(DevelopmentJson.StringArray(checkIds)),
                ReviewRequested = reviewRequested,
                Mode = policy["mode"]!.GetValue<string>(),
                Quality = policy["quality"]!.GetValue<string>(),
                State = "queued",
                Revision = 1,
                AttemptCount = 0,
                MaxAttempts = policy["maxAttempts"]!.GetValue<int>(),
                PolicySnapshotJson = policy.ToJsonString(),
                PolicyVersion = policy["policyVersion"]!.GetValue<int>(),
                IdempotencyKey = idem,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _db.DevelopmentTasks.Add(task);
            var seq = 1L;
            var evPayload = new JsonObject
            {
                ["kind"] = kind,
                ["mode"] = task.Mode,
                ["quality"] = task.Quality,
                ["maxAttempts"] = task.MaxAttempts,
                ["policyVersion"] = task.PolicyVersion
            };
            AddEvent(task.Id, seq, "task_registered", evPayload, "bridge");
            await _db.SaveChangesAsync(ct);
            return new JsonObject
            {
                ["task"] = TaskSummaryJson(task),
                ["taskDetail"] = await BuildTaskDetailAsync(task, includeEvents: false, ct),
                ["effectivePolicy"] = policy,
                ["created"] = true
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    private static List<string> ReadStringList(JsonNode? node, int maxItems, int maxLen, string field)
    {
        if (node is null)
            return [];
        if (node is not JsonArray arr)
            throw new DevelopmentApiException(400, "invalid_value", $"{field} must be an array of strings");
        var list = new List<string>();
        foreach (var item in arr)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var raw))
                throw new DevelopmentApiException(400, "invalid_value", $"{field} must be an array of strings");
            var s = raw.Trim();
            if (s.Length == 0) continue;
            if (s.Length > maxLen)
                throw new DevelopmentApiException(400, "invalid_value", $"{field} entry is too long (max {maxLen})");
            list.Add(s);
            if (list.Count > maxItems)
                throw new DevelopmentApiException(400, "invalid_value", $"{field} exceeds {maxItems} entries");
        }
        return list;
    }

    private void AddEvent(Guid taskId, long sequence, string type, JsonObject payload, string source)
    {
        if (payload.ToJsonString().Length > 8192)
            throw new DevelopmentApiException(413, "event_too_large", "event payload exceeds 8192 characters");
        var sanitized = DevelopmentRedactor.SanitizeNode(payload) as JsonObject ?? new JsonObject();
        var json = sanitized.ToJsonString();
        if (json.Length > 8192)
            throw new DevelopmentApiException(413, "event_too_large", "event payload exceeds 8192 characters");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(type + "\n" + json))).ToLowerInvariant();
        _db.DevelopmentTaskEvents.Add(new DevelopmentTaskEvent
        {
            TaskId = taskId,
            Sequence = sequence,
            Type = type.Length > 64 ? type[..64] : type,
            PayloadJson = json,
            PayloadHash = hash,
            Source = source.Length > 32 ? source[..32] : source,
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    public async Task<JsonObject> ListTasksAsync(string? projectId, Guid? sessionId, string? state, int limit, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
        {
            if (auth.ProjectId is null)
                throw new DevelopmentApiException(403, "project_scope_denied", "bridge credential has no project scope");
            if (!string.IsNullOrEmpty(projectId) && projectId != auth.ProjectId)
                throw new DevelopmentApiException(403, "project_scope_denied", "bridge credential is not scoped to this project");
            projectId = auth.ProjectId;
        }
        if (limit <= 0) limit = 50;
        limit = Math.Clamp(limit, 1, 200);
        var query = _db.DevelopmentTasks.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(projectId)) query = query.Where(t => t.ProjectId == projectId);
        if (sessionId is not null) query = query.Where(t => t.SessionId == sessionId);
        if (!string.IsNullOrWhiteSpace(state)) query = query.Where(t => t.State == state);
        var tasks = (await query.ToListAsync(ct)).OrderByDescending(t => t.CreatedAt).Take(limit).ToList();
        var arr = new JsonArray();
        foreach (var t in tasks)
            arr.Add(TaskSummaryJson(t));
        return new JsonObject { ["tasks"] = arr, ["count"] = tasks.Count };
    }

    public JsonObject TaskSummaryJson(DevelopmentTask t)
    {
        var policy = DevelopmentJson.ParseObject(t.PolicySnapshotJson);
        var evidence = DevelopmentJson.ParseNode(t.EvidenceJson) as JsonObject;
        var usage = DevelopmentJson.ParseNode(t.UsageJson) as JsonObject;
        var changedPaths = DevelopmentJson.ReadStringList(t.ChangedPathsJson, 200, 512);
        var checks = evidence?["checks"] as JsonArray;
        var now = DateTimeOffset.UtcNow;
        var end = t.CompletedAt ?? now;
        var elapsed = t.StartedAt is { } started ? Math.Max(0, (int)(end - started).TotalSeconds) : 0;
        return new JsonObject
        {
            ["id"] = t.Id,
            ["projectId"] = t.ProjectId,
            ["projectAlias"] = t.ProjectAlias,
            ["sessionId"] = t.SessionId,
            ["parentTaskId"] = t.ParentTaskId,
            ["kind"] = t.Kind,
            ["objective"] = DevelopmentRedactor.Redact(t.Objective, 300),
            ["state"] = t.State,
            ["revision"] = t.Revision,
            ["mode"] = t.Mode,
            ["quality"] = t.Quality,
            ["workerPreset"] = policy["implementationPreset"]?.GetValue<string?>(),
            ["attemptCount"] = t.AttemptCount,
            ["maxAttempts"] = t.MaxAttempts,
            ["maxRepairs"] = Math.Max(0, t.MaxAttempts - 1),
            ["elapsedSeconds"] = elapsed,
            ["deadlineAt"] = t.DeadlineAt?.ToString("O"),
            ["lastHeartbeatAt"] = t.LastHeartbeatAt?.ToString("O"),
            ["checkCount"] = checks?.Count ?? 0,
            ["changedPathCount"] = changedPaths.Count,
            ["localUsage"] = usage,
            ["lastFailureCode"] = t.LastFailureCode,
            ["errorMessage"] = t.ErrorMessage is null ? null : DevelopmentRedactor.Redact(t.ErrorMessage, 500),
            ["diffDigest"] = t.DiffDigest,
            ["createdAt"] = t.CreatedAt.ToString("O"),
            ["updatedAt"] = t.UpdatedAt.ToString("O"),
            ["startedAt"] = t.StartedAt?.ToString("O"),
            ["completedAt"] = t.CompletedAt?.ToString("O"),
            ["appliedAt"] = t.AppliedAt?.ToString("O")
        };
    }

    public async Task<JsonObject> GetTaskAsync(Guid id, DevelopmentPrincipal auth, CancellationToken ct, bool includeEvents = true)
    {
        var task = await _db.DevelopmentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "task_not_found", "task not found");
        if (!auth.CanAccessProject(task.ProjectId))
            throw new DevelopmentApiException(404, "task_not_found", "task not found");
        return await BuildTaskDetailAsync(task, includeEvents, ct);
    }

    private async Task<JsonObject> BuildTaskDetailAsync(DevelopmentTask task, bool includeEvents, CancellationToken ct)
    {
        var attempts = await _db.DevelopmentTaskAttempts.AsNoTracking().Where(a => a.TaskId == task.Id).OrderBy(a => a.AttemptNumber).ToListAsync(ct);
        var controls = (await _db.DevelopmentTaskControls.AsNoTracking().Where(c => c.TaskId == task.Id).ToListAsync(ct))
            .OrderBy(c => c.RequestedAt).ToList();
        var attemptsArr = new JsonArray();
        foreach (var a in attempts)
        {
            attemptsArr.Add(new JsonObject
            {
                ["id"] = a.Id,
                ["attemptNumber"] = a.AttemptNumber,
                ["kind"] = a.Kind,
                ["state"] = a.State,
                ["workerPreset"] = a.WorkerPreset,
                ["attemptRole"] = a.AttemptRole,
                ["targetKind"] = a.TargetKind,
                ["targetAlias"] = a.TargetAlias,
                ["provider"] = a.Provider,
                ["model"] = a.Model,
                ["targetSnapshot"] = DevelopmentJson.ParseNode(a.TargetSnapshotJson),
                ["usageRecordId"] = a.UsageRecordId,
                ["synthetic"] = a.Synthetic,
                ["processSuccess"] = a.ProcessSuccess,
                ["taskSuccess"] = a.TaskSuccess,
                ["exitCode"] = a.ExitCode,
                ["durationMs"] = a.DurationMs,
                ["diffDigest"] = a.DiffDigest,
                ["changedPaths"] = DevelopmentJson.ParseNode(a.ChangedPathsJson),
                ["checks"] = DevelopmentJson.ParseNode(a.ChecksJson),
                ["evidence"] = DevelopmentJson.ParseNode(a.EvidenceJson),
                ["usage"] = DevelopmentJson.ParseNode(a.UsageJson),
                ["failureCode"] = a.FailureCode,
                ["errorMessage"] = a.ErrorMessage,
                ["guidance"] = a.Guidance,
                ["artifactHandle"] = a.ArtifactHandle,
                ["startedAt"] = a.StartedAt.ToString("O"),
                ["completedAt"] = a.CompletedAt?.ToString("O")
            });
        }
        var controlsArr = new JsonArray();
        foreach (var c in controls)
            controlsArr.Add(ControlToJson(c));
        var detail = new JsonObject
        {
            ["summary"] = TaskSummaryJson(task),
            ["policySnapshot"] = DevelopmentJson.ParseNode(task.PolicySnapshotJson),
            ["scope"] = DevelopmentJson.ParseNode(task.ScopeJson),
            ["constraints"] = DevelopmentJson.ParseNode(task.ConstraintsJson),
            ["acceptance"] = DevelopmentJson.ParseNode(task.AcceptanceJson),
            ["checks"] = DevelopmentJson.ParseNode(task.CheckIdsJson),
            ["review"] = task.ReviewRequested,
            ["baseCommit"] = task.BaseCommit,
            ["baseBranch"] = task.BaseBranch,
            ["changedPaths"] = DevelopmentJson.ParseNode(task.ChangedPathsJson),
            ["evidence"] = DevelopmentJson.ParseNode(task.EvidenceJson),
            ["usage"] = DevelopmentJson.ParseNode(task.UsageJson),
            ["attempts"] = attemptsArr,
            ["controls"] = controlsArr
        };
        if (includeEvents)
        {
            var events = await _db.DevelopmentTaskEvents.AsNoTracking().Where(e => e.TaskId == task.Id).OrderByDescending(e => e.Sequence).Take(100).ToListAsync(ct);
            events.Reverse();
            var evArr = new JsonArray();
            foreach (var e in events)
            {
                evArr.Add(new JsonObject
                {
                    ["sequence"] = e.Sequence,
                    ["type"] = e.Type,
                    ["payload"] = DevelopmentJson.ParseNode(e.PayloadJson),
                    ["source"] = e.Source,
                    ["createdAt"] = e.CreatedAt.ToString("O")
                });
            }
            detail["events"] = evArr;
        }
        return detail;
    }

    public JsonObject ControlToJson(DevelopmentTaskControl c) => new()
    {
        ["id"] = c.Id,
        ["action"] = c.Action,
        ["state"] = c.State,
        ["requestedBy"] = c.RequestedBy,
        ["message"] = c.Message,
        ["requestedAt"] = c.RequestedAt.ToString("O"),
        ["acknowledgedAt"] = c.AcknowledgedAt?.ToString("O")
    };

    private async Task<DevelopmentTask> RequireTaskForAuthAsync(Guid taskId, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var task = await _db.DevelopmentTasks.FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new DevelopmentApiException(404, "task_not_found", "task not found");
        if (!auth.CanAccessProject(task.ProjectId))
            throw new DevelopmentApiException(404, "task_not_found", "task not found");
        return task;
    }

    private static readonly HashSet<string> LeaseRequiredStates = ["preparing", "running", "validating", "applying", "completed"];

    private async Task<List<DevelopmentLease>> ReadLeaseProofAsync(JsonObject body)
    {
        var proof = new List<DevelopmentLease>();
        if (body["leases"] is not JsonArray arr)
            return proof;
        foreach (var item in arr)
        {
            if (item is not JsonObject obj)
                continue;
            var key = obj["leaseKey"]?.GetValue<string>();
            long? fence = obj["fencingToken"] is JsonValue fv && fv.TryGetValue<long>(out var f) ? f : null;
            if (string.IsNullOrEmpty(key) || fence is null)
                continue;
            var row = await _db.DevelopmentLeases.AsNoTracking().FirstOrDefaultAsync(l => l.LeaseKey == key, default);
            if (row is not null && row.FencingToken == fence.Value)
                proof.Add(row);
        }
        return proof;
    }

    private async Task RequireValidLeaseProofAsync(DevelopmentTask task, JsonObject body, CancellationToken ct)
    {
        var proof = await ReadLeaseProofAsync(body);
        var now = DateTimeOffset.UtcNow;
        var active = (await _db.DevelopmentLeases.AsNoTracking()
            .Where(l => l.TaskId == task.Id)
            .ToListAsync(ct))
            .Where(l => l.ReleasedAt is null && l.ExpiresAt > now)
            .ToList();
        if (active.Count == 0)
            throw new DevelopmentApiException(409, "lease_lost", "no active lease for this task; further execution/integration is blocked");
        foreach (var lease in active)
        {
            var match = proof.FirstOrDefault(p => p.LeaseKey == lease.LeaseKey && p.FencingToken == lease.FencingToken && p.HolderId == lease.HolderId);
            if (match is null)
                throw new DevelopmentApiException(409, "lease_lost", $"lease {lease.LeaseKey} is not held with the current fencing token");
        }
    }

    private async Task<bool> TaskHasAnyLeaseRowsAsync(Guid taskId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await _db.DevelopmentLeases.AsNoTracking().Where(l => l.TaskId == taskId).ToListAsync(ct);
        return rows.Any(l => l.ReleasedAt is null && l.ExpiresAt > now);
    }

    private static bool IsAllowedStateTransition(string from, string to)
    {
        if (from == to) return true;
        return AllowedTransitions.TryGetValue(from, out var allowed) && allowed.Contains(to);
    }

    public async Task<JsonObject> PostEventsAsync(Guid taskId, JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var task = await RequireTaskForAuthAsync(taskId, auth, ct);
        var settings = await GetSettingsAsync(ct);
        var stateNode = body["state"];
        string? requestedState = null;
        if (stateNode is JsonValue stv && stv.TryGetValue<string>(out var s))
        {
            requestedState = s.Trim().ToLowerInvariant();
            if (!AllowedTransitions.ContainsKey(requestedState))
                throw new DevelopmentApiException(400, "invalid_state", $"unknown task state '{s}'");
        }
        if (!settings.Enabled && requestedState is not ("cancelled" or "interrupted" or "failed" or "blocked" or "conflict" or "paused" or "cancelling"))
            throw new DevelopmentApiException(403, "feature_disabled", "Guided Development is disabled on this router");
        var errorCode = body["failureCode"]?.GetValue<string?>();
        bool isFailureRecordingState = requestedState is "failed" or "cancelled" or "interrupted" or "conflict" or "blocked" or "paused" or "cancelling";
        if (requestedState is not null)
        {
            if (!IsAllowedStateTransition(task.State, requestedState))
                throw new DevelopmentApiException(409, "invalid_state_transition", $"cannot transition task from {task.State} to {requestedState}");
            if (LeaseRequiredStates.Contains(requestedState) || (!isFailureRecordingState && await TaskHasAnyLeaseRowsAsync(task.Id, ct)))
                await RequireValidLeaseProofAsync(task, body, ct);
        }
        else if (await TaskHasAnyLeaseRowsAsync(task.Id, ct) && LeaseRequiredStates.Contains(task.State))
        {
            await RequireValidLeaseProofAsync(task, body, ct);
        }

        await TaskGate.WaitAsync(ct);
        try
        {
            long maxSeq = await _db.DevelopmentTaskEvents.Where(e => e.TaskId == task.Id).MaxAsync(e => (long?)e.Sequence, ct) ?? 0;
            var incoming = new List<JsonObject>();
            if (body["events"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is JsonObject ev)
                        incoming.Add(ev);
                    else
                        throw new DevelopmentApiException(400, "invalid_event", "events entries must be objects");
                }
            }
            else if (body["type"] is JsonValue)
            {
                incoming.Add(body.DeepClone() as JsonObject ?? new JsonObject());
            }

            foreach (var ev in incoming)
            {
                long? seq = ev["sequence"] is JsonValue sv2 && sv2.TryGetValue<long>(out var sq) ? sq : null;
                var type = ev["type"]?.GetValue<string>() ?? "event";
                if (type == "event" && ev["type"] is null)
                    type = ev["kind"]?.GetValue<string>() ?? "event";
                var payload = ev["payload"] as JsonObject ?? new JsonObject();
                if (payload.ToJsonString().Length > 8192)
                    throw new DevelopmentApiException(413, "event_too_large", "event payload exceeds 8192 characters");
                var sanitized = DevelopmentRedactor.SanitizeNode(payload) as JsonObject ?? new JsonObject();
                var json = sanitized.ToJsonString();
                if (json.Length > 8192)
                    throw new DevelopmentApiException(413, "event_too_large", "event payload exceeds 8192 characters");
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(type + "\n" + json))).ToLowerInvariant();
                if (seq is null)
                {
                    seq = maxSeq + 1;
                    maxSeq = seq.Value;
                    _db.DevelopmentTaskEvents.Add(new DevelopmentTaskEvent
                    {
                        TaskId = task.Id,
                        Sequence = seq.Value,
                        Type = type.Length > 64 ? type[..64] : type,
                        PayloadJson = json,
                        PayloadHash = hash,
                        Source = "bridge",
                        CreatedAt = DateTimeOffset.UtcNow
                    });
                    continue;
                }
                var existing = await _db.DevelopmentTaskEvents.AsNoTracking().FirstOrDefaultAsync(e => e.TaskId == task.Id && e.Sequence == seq.Value, ct);
                if (existing is not null)
                {
                    if (existing.PayloadHash == hash && existing.Type == (type.Length > 64 ? type[..64] : type))
                        continue; // idempotent replay
                    throw new DevelopmentApiException(409, "duplicate_sequence_conflict", $"event sequence {seq} already exists with different content");
                }
                if (seq.Value <= maxSeq)
                    throw new DevelopmentApiException(409, "out_of_order_event", $"event sequence {seq} is not greater than the last event {maxSeq}");
                if (seq.Value > maxSeq + 1000)
                    throw new DevelopmentApiException(400, "invalid_sequence", "event sequence jumps too far ahead");
                maxSeq = seq.Value;
                _db.DevelopmentTaskEvents.Add(new DevelopmentTaskEvent
                {
                    TaskId = task.Id,
                    Sequence = seq.Value,
                    Type = type.Length > 64 ? type[..64] : type,
                    PayloadJson = json,
                    PayloadHash = hash,
                    Source = "bridge",
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }

            if (body["controlsAcknowledged"] is JsonArray acks)
            {
                foreach (var ack in acks)
                {
                    if (ack is not JsonObject ao) continue;
                    if (ao["id"] is not JsonValue idv || !idv.TryGetValue<string>(out var idStr) || !Guid.TryParse(idStr, out var cid)) continue;
                    var ctl = await _db.DevelopmentTaskControls.FirstOrDefaultAsync(c => c.Id == cid && c.TaskId == task.Id, ct);
                    if (ctl is null) continue;
                    var desired = ao["state"]?.GetValue<string>() ?? "acknowledged";
                    if (desired is not ("acknowledged" or "failed")) continue;
                    ctl.State = desired;
                    ctl.AcknowledgedAt = DateTimeOffset.UtcNow;
                    ctl.Message = DevelopmentRedactor.Redact(ao["message"]?.GetValue<string>(), 500);
                }
            }

            if (body["heartbeat"] is JsonValue hv && hv.TryGetValue<bool>(out var hb) && hb)
                task.LastHeartbeatAt = DateTimeOffset.UtcNow;
            else if (incoming.Count > 0)
                task.LastHeartbeatAt = DateTimeOffset.UtcNow;

            if (requestedState is not null)
            {
                var prev = task.State;
                task.State = requestedState;
                if (requestedState is "preparing" or "running" or "validating" or "applying")
                {
                    task.StartedAt ??= DateTimeOffset.UtcNow;
                    if (requestedState is "preparing" or "running" && prev is "failed" or "awaiting_review" or "blocked" or "conflict" or "paused" or "interrupted")
                    {
                        task.CompletedAt = null;
                        task.AppliedAt = null;
                    }
                }
                else if (requestedState is "awaiting_review")
                {
                    task.CompletedAt = null;
                }
                else if (requestedState is "completed" or "cancelled" or "failed" or "interrupted" or "conflict")
                {
                    task.CompletedAt = DateTimeOffset.UtcNow;
                }
                if (!string.IsNullOrWhiteSpace(errorCode))
                    task.LastFailureCode = errorCode.Length > 128 ? errorCode[..128] : errorCode;
                if (body["errorMessage"] is JsonValue em && em.TryGetValue<string>(out var emsg))
                    task.ErrorMessage = DevelopmentRedactor.Redact(emsg, 1024);
            }
            if (body["progress"] is JsonValue pv && pv.TryGetValue<string>(out var progress))
                task.LastHeartbeatAt = DateTimeOffset.UtcNow;

            task.Revision++;
            task.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);

            var controls = (await _db.DevelopmentTaskControls.AsNoTracking()
                .Where(c => c.TaskId == task.Id && c.State == "requested")
                .ToListAsync(ct)).OrderBy(c => c.RequestedAt).ToList();
            var controlsArr = new JsonArray();
            foreach (var c in controls)
                controlsArr.Add(ControlToJson(c));
            return new JsonObject
            {
                ["taskRevision"] = task.Revision,
                ["taskState"] = task.State,
                ["lastSequence"] = maxSeq,
                ["controls"] = controlsArr,
                ["taskUpdatedAt"] = task.UpdatedAt.ToString("O")
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> RecordAttemptAsync(Guid taskId, JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var task = await RequireTaskForAuthAsync(taskId, auth, ct);
        var settings = await GetSettingsAsync(ct);
        if (!settings.Enabled)
            throw new DevelopmentApiException(403, "feature_disabled", "Guided Development is disabled on this router");
        if (LeaseRequiredStates.Contains(task.State) || await TaskHasAnyLeaseRowsAsync(task.Id, ct))
            await RequireValidLeaseProofAsync(task, body, ct);
        if (body["attemptNumber"] is not JsonValue nv || !nv.TryGetValue<int>(out var attemptNumber) || attemptNumber < 1)
            throw new DevelopmentApiException(400, "invalid_attempt", "attemptNumber must be a positive integer");
        if (attemptNumber > task.MaxAttempts)
            throw new DevelopmentApiException(422, "attempt_limit_reached", $"attempt {attemptNumber} exceeds the task limit of {task.MaxAttempts}");
        var kind = (body["kind"]?.GetValue<string>() ?? "initial").Trim();
        if (kind.Length > 32) kind = kind[..32];
        var state = (body["state"]?.GetValue<string>() ?? "completed").Trim();
        if (state.Length > 32) state = state[..32];
        bool? processSuccess = body["processSuccess"] is JsonValue psv && psv.TryGetValue<bool>(out var ps) ? ps : null;
        bool? taskSuccess = body["taskSuccess"] is JsonValue tsv && tsv.TryGetValue<bool>(out var ts) ? ts : null;
        if (taskSuccess == true && processSuccess is false)
            throw new DevelopmentApiException(400, "invalid_attempt", "taskSuccess cannot be true when processSuccess is false");
        int? exitCode = body["exitCode"] is JsonValue ecv && ecv.TryGetValue<int>(out var ec) ? ec : null;
        int? durationMs = body["durationMs"] is JsonValue dmv && dmv.TryGetValue<int>(out var dm) ? dm : null;
        var failureCode = body["failureCode"]?.GetValue<string?>();
        if (failureCode is not null && failureCode.Length > 128) failureCode = failureCode[..128];
        var failureCategory = body["failureCategory"]?.GetValue<string?>();
        if (failureCategory is not null)
        {
            failureCategory = failureCategory.Trim().ToLowerInvariant();
            if (failureCategory.Length == 0) failureCategory = null;
            else if (!System.Text.RegularExpressions.Regex.IsMatch(failureCategory, @"^[a-z][a-z0-9_]{0,63}$"))
                throw new DevelopmentApiException(400, "invalid_failure_category", "failureCategory must be a safe lowercase token");
        }
        int? recoveredFromAttempt = body["recoveredFromAttempt"] is JsonValue rfv && rfv.TryGetValue<int>(out var rfa) && rfa > 0 ? rfa : null;
        var errorMessage = DevelopmentRedactor.Redact(body["errorMessage"]?.GetValue<string>(), 1024);
        var guidance = DevelopmentRedactor.Redact(body["guidance"]?.GetValue<string>(), 2000);
        var diffDigest = body["diffDigest"]?.GetValue<string?>();
        if (diffDigest is not null && diffDigest.Length > 128) diffDigest = diffDigest[..128];
        var baseCommit = body["baseCommit"]?.GetValue<string?>();
        if (baseCommit is not null && baseCommit.Length > 128) baseCommit = baseCommit[..128];
        var artifactHandle = body["artifactHandle"]?.GetValue<string?>();
        if (artifactHandle is not null && artifactHandle.Length > 256) artifactHandle = artifactHandle[..256];
        var changedPaths = body["changedPaths"] is JsonArray cpa ? ReadStringList(cpa, 200, 512, "changedPaths") : [];
        JsonObject? checks = body["checks"] as JsonObject;
        if (checks is not null)
        {
            var sanitizedChecks = DevelopmentRedactor.SanitizeNode(checks) as JsonObject ?? new JsonObject();
            var checksJson = sanitizedChecks.ToJsonString();
            if (checksJson.Length > 12000)
                throw new DevelopmentApiException(413, "attempt_too_large", "checks payload is too large");
            checks = sanitizedChecks;
        }
        JsonObject? evidence = body["evidence"] as JsonObject;
        string? evidenceJson = null;
        if (evidence is not null)
        {
            var sanitizedEvidence = DevelopmentRedactor.SanitizeNode(evidence) as JsonObject ?? new JsonObject();
            evidenceJson = sanitizedEvidence.ToJsonString();
            if (evidenceJson.Length > 16384)
                throw new DevelopmentApiException(413, "attempt_too_large", "evidence payload is too large");
        }
        JsonObject? usage = body["usage"] as JsonObject;
        string? usageJson = usage is null ? null : (DevelopmentRedactor.SanitizeNode(usage) as JsonObject ?? new JsonObject()).ToJsonString();
        bool synthetic = body["synthetic"] is JsonValue synV && synV.TryGetValue<bool>(out var synB) && synB;
        var workerPreset = body["workerPreset"]?.GetValue<string?>();
        if (workerPreset is not null && workerPreset.Length > 256) workerPreset = workerPreset[..256];
        var attemptRole = body["attemptRole"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(attemptRole))
            attemptRole = task.Kind switch { "review" => "review", "inspect" => "fast", _ => "implementation" };
        attemptRole = attemptRole.Trim().ToLowerInvariant();
        if (attemptRole is not ("implementation" or "fast" or "review"))
            throw new DevelopmentApiException(400, "invalid_attempt_role", "attemptRole must be implementation, fast, or review");
        var targetKind = body["targetKind"]?.GetValue<string?>();
        if (targetKind is not null)
        {
            targetKind = targetKind.Trim().ToLowerInvariant();
            if (targetKind is not ("local" or "external"))
                throw new DevelopmentApiException(400, "invalid_target_kind", "targetKind must be local or external");
        }
        var targetAlias = body["targetAlias"]?.GetValue<string?>();
        if (targetAlias is not null && targetAlias.Length > 128) targetAlias = targetAlias[..128];
        var provider = body["provider"]?.GetValue<string?>();
        if (provider is not null && provider.Length > 64) provider = provider[..64];
        var model = body["model"]?.GetValue<string?>();
        if (model is not null && model.Length > 256) model = model[..256];
        string? targetSnapshotJson = null;
        if (body["targetSnapshot"] is JsonObject tsObj)
        {
            targetSnapshotJson = (DevelopmentRedactor.SanitizeNode(tsObj) as JsonObject ?? new JsonObject()).ToJsonString();
            if (targetSnapshotJson.Length > 8192)
                throw new DevelopmentApiException(413, "attempt_too_large", "targetSnapshot is too large");
        }

        await TaskGate.WaitAsync(ct);
        try
        {
            var existing = await _db.DevelopmentTaskAttempts.FirstOrDefaultAsync(a => a.TaskId == taskId && a.AttemptNumber == attemptNumber, ct);
            if (existing is not null)
            {
                // Idempotent replay when core outcome matches; conflicting duplicate is rejected.
                if (existing.State == state && existing.FailureCode == failureCode && existing.DiffDigest == diffDigest)
                {
                    await EnsureUsageRecordForExistingAttemptAsync(task, existing, settings, ct);
                    return new JsonObject
                    {
                        ["attempt"] = AttemptToJson(existing),
                        ["taskRevision"] = task.Revision,
                        ["taskState"] = task.State,
                        ["created"] = false,
                        ["usageRecordId"] = existing.UsageRecordId,
                        ["usageRecorded"] = existing.UsageRecordId is not null
                    };
                }
                throw new DevelopmentApiException(409, "attempt_conflict", $"attempt {attemptNumber} already exists with a different outcome");
            }
            var maxAttempt = await _db.DevelopmentTaskAttempts.Where(a => a.TaskId == taskId).MaxAsync(a => (int?)a.AttemptNumber, ct) ?? 0;
            if (attemptNumber != maxAttempt + 1)
                throw new DevelopmentApiException(409, "attempt_out_of_order", $"expected attempt {maxAttempt + 1}, got {attemptNumber}");
            var attempt = new DevelopmentTaskAttempt
            {
                TaskId = taskId,
                AttemptNumber = attemptNumber,
                Kind = kind,
                State = state,
                WorkerPreset = workerPreset,
                AttemptRole = attemptRole,
                TargetKind = targetKind,
                TargetAlias = targetAlias,
                Provider = provider,
                Model = model,
                TargetSnapshotJson = targetSnapshotJson,
                Synthetic = synthetic,
                ProcessSuccess = processSuccess,
                TaskSuccess = taskSuccess,
                ExitCode = exitCode,
                DurationMs = durationMs,
                BaseCommit = baseCommit,
                DiffDigest = diffDigest,
                ChangedPathsJson = DevelopmentJson.Serialize(DevelopmentJson.StringArray(changedPaths)),
                ChecksJson = checks?.ToJsonString(),
                EvidenceJson = evidenceJson,
                UsageHistorySuppressed = !settings.UsageHistoryEnabled,
                UsageJson = usageJson,
                FailureCode = failureCode,
                FailureCategory = failureCategory,
                RecoveredFromAttempt = recoveredFromAttempt,
                ErrorMessage = string.IsNullOrEmpty(errorMessage) ? null : errorMessage,
                Guidance = string.IsNullOrEmpty(guidance) ? null : guidance,
                ArtifactHandle = artifactHandle,
                StartedAt = body["startedAt"] is JsonValue sav && sav.TryGetValue<string>(out var sast) && DateTimeOffset.TryParse(sast, out var sat) ? sat : DateTimeOffset.UtcNow,
                CompletedAt = body["completedAt"] is JsonValue cav && cav.TryGetValue<string>(out var cast) && DateTimeOffset.TryParse(cast, out var cat) ? cat : DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow
            };
            if (settings.UsageHistoryEnabled)
            {
                var usageRecord = BuildUsageRecord(
                    settings.RouterId, task, attempt, usage, parseFailed: false, DateTimeOffset.UtcNow,
                    provenance: "attempt_submission",
                    dedupKey: UsageDedupKey(settings.RouterId, task.ProjectId, task.SessionId, task.Id, attemptNumber));
                _db.DevelopmentUsageRecords.Add(usageRecord);
                attempt.UsageRecordId = usageRecord.Id;
            }
            _db.DevelopmentTaskAttempts.Add(attempt);
            task.AttemptCount = Math.Max(task.AttemptCount, attemptNumber);
            if (diffDigest is not null) task.DiffDigest = diffDigest;
            if (body["changedPaths"] is not null)
                task.ChangedPathsJson = DevelopmentJson.Serialize(DevelopmentJson.StringArray(changedPaths));
            if (usageJson is not null) task.UsageJson = usageJson;
            if (evidenceJson is not null) task.EvidenceJson = evidenceJson;
            if (failureCode is not null) task.LastFailureCode = failureCode;
            if (!string.IsNullOrEmpty(errorMessage)) task.ErrorMessage = errorMessage;
            if (baseCommit is not null) task.BaseCommit = baseCommit;
            task.Revision++;
            task.UpdatedAt = DateTimeOffset.UtcNow;
            if (state == "running") task.LastHeartbeatAt = task.UpdatedAt;
            await _db.SaveChangesAsync(ct);
            return new JsonObject
            {
                ["attempt"] = AttemptToJson(attempt),
                ["taskRevision"] = task.Revision,
                ["taskState"] = task.State,
                ["created"] = true,
                ["usageRecordId"] = attempt.UsageRecordId,
                ["usageRecorded"] = attempt.UsageRecordId is not null
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    private JsonObject AttemptToJson(DevelopmentTaskAttempt a) => new()
    {
        ["id"] = a.Id,
        ["taskId"] = a.TaskId,
        ["attemptNumber"] = a.AttemptNumber,
        ["kind"] = a.Kind,
        ["state"] = a.State,
        ["workerPreset"] = a.WorkerPreset,
        ["attemptRole"] = a.AttemptRole,
        ["targetKind"] = a.TargetKind,
        ["targetAlias"] = a.TargetAlias,
        ["provider"] = a.Provider,
        ["model"] = a.Model,
        ["targetSnapshot"] = DevelopmentJson.ParseNode(a.TargetSnapshotJson),
        ["usageRecordId"] = a.UsageRecordId,
        ["synthetic"] = a.Synthetic,
        ["processSuccess"] = a.ProcessSuccess,
        ["taskSuccess"] = a.TaskSuccess,
        ["exitCode"] = a.ExitCode,
        ["durationMs"] = a.DurationMs,
        ["baseCommit"] = a.BaseCommit,
        ["diffDigest"] = a.DiffDigest,
        ["changedPaths"] = DevelopmentJson.ParseNode(a.ChangedPathsJson),
        ["checks"] = DevelopmentJson.ParseNode(a.ChecksJson),
        ["evidence"] = DevelopmentJson.ParseNode(a.EvidenceJson),
        ["usage"] = DevelopmentJson.ParseNode(a.UsageJson),
        ["failureCode"] = a.FailureCode,
        ["failureCategory"] = a.FailureCategory,
        ["recoveredFromAttempt"] = a.RecoveredFromAttempt,
        ["errorMessage"] = a.ErrorMessage,
        ["guidance"] = a.Guidance,
        ["artifactHandle"] = a.ArtifactHandle,
        ["startedAt"] = a.StartedAt.ToString("O"),
        ["completedAt"] = a.CompletedAt?.ToString("O")
    };

    public async Task<JsonObject> ControlTaskAsync(Guid taskId, string action, JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var task = await RequireTaskForAuthAsync(taskId, auth, ct);
        if (action is not ("pause" or "resume" or "cancel"))
            throw new DevelopmentApiException(404, "unknown_action", $"unknown task action '{action}'");
        await TaskGate.WaitAsync(ct);
        try
        {
            if (action == "cancel" && task.State is "cancelled" or "cancelling")
            {
                var existingControls = await PendingControlsAsync(task.Id, ct);
                return new JsonObject { ["task"] = TaskSummaryJson(task), ["pendingControls"] = existingControls, ["idempotent"] = true };
            }
            if (action is "pause" or "resume")
            {
                var pendingSame = await _db.DevelopmentTaskControls.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.TaskId == task.Id && c.Action == action && c.State == "requested", ct);
                if (pendingSame is not null)
                    return new JsonObject { ["task"] = TaskSummaryJson(task), ["control"] = ControlToJson(pendingSame), ["pendingControls"] = await PendingControlsAsync(task.Id, ct), ["idempotent"] = true };
            }
            if (action is "pause" or "resume" && task.State is "completed" or "cancelled" or "conflict")
                throw new DevelopmentApiException(409, "task_terminal", $"task is already {task.State}");
            var control = new DevelopmentTaskControl
            {
                TaskId = task.Id,
                Action = action,
                State = "requested",
                RequestedBy = auth.IsAdmin ? "dashboard" : "bridge",
                Message = DevelopmentRedactor.Redact(body["message"]?.GetValue<string>(), 500),
                RequestedAt = DateTimeOffset.UtcNow
            };
            _db.DevelopmentTaskControls.Add(control);
            if (action == "cancel" && task.State is not ("cancelled" or "completed" or "conflict"))
            {
                if (IsAllowedStateTransition(task.State, "cancelling"))
                    task.State = "cancelling";
            }
            task.Revision++;
            task.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return new JsonObject
            {
                ["task"] = TaskSummaryJson(task),
                ["control"] = ControlToJson(control),
                ["pendingControls"] = await PendingControlsAsync(task.Id, ct)
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    private async Task<JsonArray> PendingControlsAsync(Guid taskId, CancellationToken ct)
    {
        var controls = (await _db.DevelopmentTaskControls.AsNoTracking()
            .Where(c => c.TaskId == taskId && c.State == "requested").ToListAsync(ct)).OrderBy(c => c.RequestedAt).ToList();
        var arr = new JsonArray();
        foreach (var c in controls) arr.Add(ControlToJson(c));
        return arr;
    }

    public async Task<JsonObject> PostApplyResultAsync(Guid taskId, JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var task = await RequireTaskForAuthAsync(taskId, auth, ct);
        var settings = await GetSettingsAsync(ct);
        if (!settings.Enabled)
            throw new DevelopmentApiException(403, "feature_disabled", "Guided Development is disabled on this router");
        var digest = body["digest"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(digest))
            throw new DevelopmentApiException(400, "digest_required", "digest is required");
        var state = body["state"]?.GetValue<string?>() ?? "completed";
        if (state is not ("completed" or "conflict" or "failed"))
            throw new DevelopmentApiException(400, "invalid_state", "apply-result state must be completed, conflict, or failed");
        if (task.State == "completed")
        {
            if (task.DiffDigest == digest)
            {
                return new JsonObject { ["task"] = TaskSummaryJson(task), ["idempotent"] = true };
            }
            throw new DevelopmentApiException(409, "task_completed", "task already completed with a different digest");
        }
        if (state == "completed")
            await RequireValidLeaseProofAsync(task, body, ct);
        if (task.DiffDigest is not null && task.DiffDigest != digest)
            throw new DevelopmentApiException(409, "stale_digest", "apply digest does not match the task's reviewed digest");
        if (state == "completed" && task.DiffDigest is null)
            throw new DevelopmentApiException(409, "stale_digest", "task has no recorded reviewed digest to apply");
        if (state == "completed" && task.State is not ("applying" or "awaiting_review" or "validating"))
            throw new DevelopmentApiException(409, "invalid_state_transition", $"cannot apply from state {task.State}");

        await TaskGate.WaitAsync(ct);
        try
        {
            task.DiffDigest = digest;
            if (state == "completed")
            {
                task.State = "completed";
                task.AppliedAt = DateTimeOffset.UtcNow;
                task.CompletedAt = DateTimeOffset.UtcNow;
                task.LastFailureCode = null;
                task.ErrorMessage = null;
            }
            else if (state == "conflict")
            {
                task.State = "conflict";
                task.CompletedAt = DateTimeOffset.UtcNow;
                task.LastFailureCode = body["errorCode"]?.GetValue<string?>() ?? "conflict";
                task.ErrorMessage = DevelopmentRedactor.Redact(body["errorMessage"]?.GetValue<string>(), 1024);
            }
            else
            {
                task.State = "failed";
                task.CompletedAt = DateTimeOffset.UtcNow;
                task.LastFailureCode = body["errorCode"]?.GetValue<string?>() ?? "apply_failed";
                task.ErrorMessage = DevelopmentRedactor.Redact(body["errorMessage"]?.GetValue<string>(), 1024);
            }
            if (body["evidence"] is JsonObject ev)
            {
                var evJson = (DevelopmentRedactor.SanitizeNode(ev) as JsonObject ?? new JsonObject()).ToJsonString();
                if (evJson.Length <= 16384)
                    task.EvidenceJson = evJson;
            }
            task.Revision++;
            task.UpdatedAt = DateTimeOffset.UtcNow;
            var seq = (await _db.DevelopmentTaskEvents.Where(e => e.TaskId == task.Id).MaxAsync(e => (long?)e.Sequence, ct) ?? 0) + 1;
            AddEvent(task.Id, seq, "apply_result", new JsonObject
            {
                ["state"] = state,
                ["digest"] = digest,
                ["errorCode"] = task.LastFailureCode
            }, "bridge");
            if (state == "completed")
            {
                // Terminal completion releases task leases automatically (fencing prevents replays).
                var leases = await _db.DevelopmentLeases.Where(l => l.TaskId == task.Id && l.ReleasedAt == null).ToListAsync(ct);
                foreach (var lease in leases) lease.ReleasedAt = DateTimeOffset.UtcNow;
            }
            await _db.SaveChangesAsync(ct);
            return new JsonObject { ["task"] = TaskSummaryJson(task), ["created"] = true };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    // ==================== LEASES ====================

    public async Task<JsonObject> AcquireLeasesAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var settings = await GetSettingsAsync(ct);
        if (!settings.Enabled)
            throw new DevelopmentApiException(403, "feature_disabled", "Guided Development is disabled on this router");
        if (body["holderId"] is not JsonValue hv || !hv.TryGetValue<string>(out var holderId) || string.IsNullOrWhiteSpace(holderId) || holderId.Length > 128)
            throw new DevelopmentApiException(400, "invalid_holder", "holderId is required (max 128 chars)");
        if (body["keys"] is not JsonArray keysArr || keysArr.Count == 0 || keysArr.Count > 8)
            throw new DevelopmentApiException(400, "invalid_leases", "keys must be a non-empty array");
        var keys = new List<string>();
        foreach (var k in keysArr)
        {
            if (k is not JsonValue kv || !kv.TryGetValue<string>(out var key) || !LeaseKeyRx.IsMatch(key))
                throw new DevelopmentApiException(400, "invalid_lease_key", "invalid lease key");
            if (!keys.Contains(key)) keys.Add(key);
        }
        Guid? taskId = null;
        if (body["taskId"] is JsonValue tsv && tsv.TryGetValue<string>(out var tstr) && Guid.TryParse(tstr, out var tid))
            taskId = tid;
        int ttl = body["ttlSeconds"] is JsonValue tv && tv.TryGetValue<int>(out var t) ? t : 60;
        if (ttl < 5 || ttl > 600)
            throw new DevelopmentApiException(400, "invalid_ttl", "ttlSeconds must be 5..600");
        if (!auth.IsAdmin)
        {
            if (auth.ProjectId is null)
                throw new DevelopmentApiException(403, "project_scope_denied", "bridge credential has no project scope");
            foreach (var key in keys)
            {
                if (key.StartsWith("workspace:", StringComparison.Ordinal) && key != "workspace:" + auth.ProjectId)
                    throw new DevelopmentApiException(403, "project_scope_denied", "workspace lease must match the bridge credential project");
            }
            if (taskId is { } checkTid)
            {
                var task = await _db.DevelopmentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == checkTid, ct);
                if (task is null || task.ProjectId != auth.ProjectId)
                    throw new DevelopmentApiException(404, "task_not_found", "task not found");
            }
        }
        string? projectIdForLease = auth.ProjectId;
        if (taskId is { } tid2)
        {
            var task = await _db.DevelopmentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid2, ct);
            projectIdForLease = task?.ProjectId ?? projectIdForLease;
        }
        await LeaseGate.WaitAsync(ct);
        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var rows = await _db.DevelopmentLeases.Where(l => keys.Contains(l.LeaseKey)).ToListAsync(ct);
            var result = new JsonArray();
            foreach (var key in keys)
            {
                var row = rows.FirstOrDefault(r => r.LeaseKey == key);
                if (row is not null)
                {
                    bool active = row.ReleasedAt is null && row.ExpiresAt > now && !string.IsNullOrEmpty(row.HolderId);
                    bool sameHolder = active && row.HolderId == holderId && row.TaskId == taskId;
                    if (active && !sameHolder)
                    {
                        await tx.RollbackAsync(ct);
                        throw new DevelopmentApiException(423, "lease_conflict", $"lease '{key}' is held by another worker", new
                        {
                            leaseKey = key,
                            holderId = row.HolderId,
                            taskId = row.TaskId,
                            expiresAt = row.ExpiresAt.ToString("O")
                        });
                    }
                    if (sameHolder)
                    {
                        row.ExpiresAt = now.AddSeconds(ttl);
                    }
                    else
                    {
                        row.HolderId = holderId;
                        row.TaskId = taskId;
                        row.ProjectId = projectIdForLease;
                        row.FencingToken += 1;
                        row.AcquiredAt = now;
                        row.ExpiresAt = now.AddSeconds(ttl);
                        row.ReleasedAt = null;
                    }
                }
                else
                {
                    row = new DevelopmentLease
                    {
                        LeaseKey = key,
                        HolderId = holderId,
                        TaskId = taskId,
                        ProjectId = projectIdForLease,
                        FencingToken = 1,
                        AcquiredAt = now,
                        ExpiresAt = now.AddSeconds(ttl),
                        ReleasedAt = null
                    };
                    _db.DevelopmentLeases.Add(row);
                }
                result.Add(LeaseToJson(row));
            }
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new JsonObject { ["leases"] = result, ["acquired"] = true };
        }
        finally
        {
            LeaseGate.Release();
        }
    }

    private static JsonObject LeaseToJson(DevelopmentLease l) => new()
    {
        ["leaseKey"] = l.LeaseKey,
        ["holderId"] = l.HolderId,
        ["taskId"] = l.TaskId,
        ["fencingToken"] = l.FencingToken,
        ["acquiredAt"] = l.AcquiredAt.ToString("O"),
        ["expiresAt"] = l.ExpiresAt.ToString("O")
    };

    public async Task<JsonObject> RenewLeasesAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (body["holderId"] is not JsonValue hv || !hv.TryGetValue<string>(out var holderId) || string.IsNullOrWhiteSpace(holderId))
            throw new DevelopmentApiException(400, "invalid_holder", "holderId is required");
        int ttl = body["ttlSeconds"] is JsonValue tv && tv.TryGetValue<int>(out var t) ? t : 60;
        if (ttl < 5 || ttl > 600)
            throw new DevelopmentApiException(400, "invalid_ttl", "ttlSeconds must be 5..600");
        if (body["leases"] is not JsonArray arr || arr.Count == 0)
            throw new DevelopmentApiException(400, "invalid_leases", "leases array is required");
        await LeaseGate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var result = new JsonArray();
            foreach (var item in arr)
            {
                if (item is not JsonObject obj)
                    throw new DevelopmentApiException(400, "invalid_leases", "invalid lease entry");
                var key = obj["leaseKey"]?.GetValue<string>();
                long? fence = obj["fencingToken"] is JsonValue fv && fv.TryGetValue<long>(out var f) ? f : null;
                if (string.IsNullOrEmpty(key) || fence is null)
                    throw new DevelopmentApiException(400, "invalid_leases", "leaseKey and fencingToken are required");
                var row = await _db.DevelopmentLeases.FirstOrDefaultAsync(l => l.LeaseKey == key, ct);
                if (row is null || row.ReleasedAt is not null || row.HolderId != holderId || row.FencingToken != fence.Value || row.ExpiresAt <= now)
                {
                    throw new DevelopmentApiException(409, "lease_lost", $"lease '{key}' is no longer held with fencing token {fence}");
                }
                if (!auth.IsAdmin && auth.ProjectId is not null && row.ProjectId is not null && row.ProjectId != auth.ProjectId)
                    throw new DevelopmentApiException(403, "project_scope_denied", "lease belongs to another project");
                row.ExpiresAt = now.AddSeconds(ttl);
                result.Add(LeaseToJson(row));
            }
            await _db.SaveChangesAsync(ct);
            return new JsonObject { ["leases"] = result, ["renewed"] = true };
        }
        finally
        {
            LeaseGate.Release();
        }
    }

    public async Task<JsonObject> ReleaseLeasesAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (body["holderId"] is not JsonValue hv || !hv.TryGetValue<string>(out var holderId))
            throw new DevelopmentApiException(400, "invalid_holder", "holderId is required");
        if (body["leases"] is not JsonArray arr)
            throw new DevelopmentApiException(400, "invalid_leases", "leases array is required");
        await LeaseGate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var released = new JsonArray();
            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                var key = obj["leaseKey"]?.GetValue<string>();
                long? fence = obj["fencingToken"] is JsonValue fv && fv.TryGetValue<long>(out var f) ? f : null;
                if (string.IsNullOrEmpty(key)) continue;
                var row = await _db.DevelopmentLeases.FirstOrDefaultAsync(l => l.LeaseKey == key, ct);
                if (row is null) continue;
                if (!auth.IsAdmin && auth.ProjectId is not null && row.ProjectId is not null && row.ProjectId != auth.ProjectId)
                    throw new DevelopmentApiException(403, "project_scope_denied", "lease belongs to another project");
                if (row.HolderId != holderId || (fence is not null && row.FencingToken != fence.Value))
                {
                    if (row.ReleasedAt is not null) { released.Add(LeaseToJson(row)); continue; }
                    throw new DevelopmentApiException(409, "lease_lost", $"lease '{key}' is held by another holder/fence");
                }
                if (row.ReleasedAt is null)
                {
                    row.ReleasedAt = now;
                    row.ExpiresAt = now;
                }
                released.Add(LeaseToJson(row));
            }
            await _db.SaveChangesAsync(ct);
            return new JsonObject { ["released"] = released };
        }
        finally
        {
            LeaseGate.Release();
        }
    }

    // ==================== CREDENTIALS ====================

    public async Task<JsonObject> ListCredentialsAsync(string? projectId, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "credential administration requires local administration");
        var q = _db.DevelopmentCredentials.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(projectId)) q = q.Where(c => c.ProjectId == projectId);
        var rows = (await q.ToListAsync(ct)).OrderByDescending(c => c.CreatedAt).ToList();
        var arr = new JsonArray();
        foreach (var c in rows) arr.Add(CredentialToJson(c));
        return new JsonObject { ["credentials"] = arr };
    }

    private static JsonObject CredentialToJson(DevelopmentCredential c) => new()
    {
        ["id"] = c.Id,
        ["name"] = c.Name,
        ["prefix"] = c.TokenPrefix,
        ["projectId"] = c.ProjectId,
        ["scopes"] = DevelopmentJson.StringArray(c.Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
        ["enabled"] = c.Enabled,
        ["createdAt"] = c.CreatedAt.ToString("O"),
        ["expiresAt"] = c.ExpiresAt?.ToString("O"),
        ["lastUsedAt"] = c.LastUsedAt?.ToString("O"),
        ["revokedAt"] = c.RevokedAt?.ToString("O"),
        ["replacedById"] = c.ReplacedById
    };

    private async Task<(DevelopmentCredential Cred, string Token)> CreateCredentialInternalAsync(
        string projectId, string name, IReadOnlyList<string>? scopes, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        projectId = RequireProjectId(projectId);
        if (string.IsNullOrWhiteSpace(name)) name = $"guided-bridge:{projectId}";
        name = name.Trim();
        if (name.Length > 160) throw new DevelopmentApiException(400, "invalid_name", "credential name is too long");
        var finalScopes = scopes is { Count: > 0 } ? scopes : ["bridge"];
        foreach (var s in finalScopes)
            if (s is not ("bridge" or "admin")) throw new DevelopmentApiException(400, "invalid_scope", "scope must be bridge");
        var token = DevelopmentRedactor.GenerateCredentialToken();
        var cred = new DevelopmentCredential
        {
            Name = name,
            TokenHash = DevelopmentRedactor.HashToken(token),
            TokenPrefix = token.Length > 12 ? token[..12] : token,
            ProjectId = projectId,
            Scopes = string.Join(',', finalScopes),
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt
        };
        _db.DevelopmentCredentials.Add(cred);
        return (cred, token);
    }

    public async Task<JsonObject> CreateCredentialAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "credential administration requires local administration");
        var projectId = RequireProjectId(body["projectId"]?.GetValue<string>());
        var name = body["name"]?.GetValue<string?>() ?? $"guided-bridge:{projectId}";
        var scopes = ReadStringList(body["scopes"], 8, 32, "scopes");
        DateTimeOffset? expires = null;
        if (body["expiresAt"] is JsonValue ev && ev.TryGetValue<string>(out var exps) && !string.IsNullOrWhiteSpace(exps))
        {
            if (!DateTimeOffset.TryParse(exps, out var parsed))
                throw new DevelopmentApiException(400, "invalid_expiry", "expiresAt must be ISO-8601");
            expires = parsed;
        }
        var (cred, token) = await CreateCredentialInternalAsync(projectId, name, scopes, expires, ct);
        await _db.SaveChangesAsync(ct);
        return new JsonObject { ["credential"] = CredentialToJson(cred), ["token"] = token };
    }

    public async Task<JsonObject> RevokeCredentialAsync(Guid id, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "credential administration requires local administration");
        var cred = await _db.DevelopmentCredentials.FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "credential_not_found", "credential not found");
        if (cred.Enabled || cred.RevokedAt is null)
        {
            cred.Enabled = false;
            cred.RevokedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        return new JsonObject { ["credential"] = CredentialToJson(cred), ["revoked"] = true };
    }

    public async Task<JsonObject> RotateCredentialAsync(Guid id, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "credential administration requires local administration");
        var old = await _db.DevelopmentCredentials.FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "credential_not_found", "credential not found");
        if (!old.Enabled || old.RevokedAt is not null)
            throw new DevelopmentApiException(409, "credential_revoked", "cannot rotate a revoked credential");
        var scopes = old.Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var (cred, token) = await CreateCredentialInternalAsync(old.ProjectId, old.Name, scopes, old.ExpiresAt, ct);
        old.Enabled = false;
        old.RevokedAt = DateTimeOffset.UtcNow;
        old.ReplacedById = cred.Id;
        await _db.SaveChangesAsync(ct);
        return new JsonObject { ["credential"] = CredentialToJson(cred), ["token"] = token, ["replacedCredentialId"] = old.Id };
    }

    public JsonObject GetStatus(DevelopmentSettings s) => new()
    {
        ["contractVersion"] = "guided-development-v1",
        ["feature"] = "guided-development",
        ["enabled"] = s.Enabled,
        ["availableModes"] = DevelopmentJson.StringArray(DevelopmentPolicy.AvailableModes),
        ["unavailableModes"] = DevelopmentJson.StringArray(DevelopmentPolicy.UnavailableModes),
        ["policyVersion"] = DevelopmentPolicy.PolicyVersion
    };
}
