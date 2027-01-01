using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Models;

namespace LR.Core.Services.Development;

/// <summary>Phase 1.5 external target metadata, consent audit mirrors and target validation.</summary>
public sealed partial class DevelopmentService
{
    private static readonly Regex TargetAliasRx = new(@"^[a-z][a-z0-9_-]{1,63}$", RegexOptions.Compiled);
    private static readonly Regex TargetIdRx = new(@"^[A-Za-z0-9][A-Za-z0-9_.:@-]{0,255}$", RegexOptions.Compiled);
    private static readonly Regex ProjectScopeRx = new(@"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}$", RegexOptions.Compiled);
    private static readonly Regex LimitKeyRx = new(@"^[a-z][A-Za-z0-9]{0,63}$", RegexOptions.Compiled);

    private static readonly string[] ForbiddenTargetKeys =
    [
        "baseUrl", "url", "endpoint", "host", "command", "cmd", "args", "secret", "secretRef", "apiKey", "key",
        "token", "password", "headers", "cookies"
    ];

    public async Task<Dictionary<string, JsonObject>> GetExternalTargetsMapAsync(CancellationToken ct)
    {
        var rows = await _db.DevelopmentExternalTargets.AsNoTracking().OrderBy(t => t.Alias).ToListAsync(ct);
        return rows.ToDictionary(t => t.Alias, t => ExternalTargetToJson(t), StringComparer.Ordinal);
    }

    public async Task<JsonArray> ListExternalTargetsArrayAsync(CancellationToken ct)
    {
        var rows = await _db.DevelopmentExternalTargets.AsNoTracking().OrderBy(t => t.Alias).ToListAsync(ct);
        var arr = new JsonArray();
        foreach (var t in rows)
            arr.Add(ExternalTargetToJson(t));
        return arr;
    }

    private static JsonObject ExternalTargetToJson(DevelopmentExternalTarget t) => new()
    {
        ["alias"] = t.Alias,
        ["provider"] = t.Provider,
        ["model"] = t.Model,
        ["enabled"] = t.Enabled,
        ["limits"] = DevelopmentJson.ParseObject(t.LimitsJson),
        ["disclosure"] = DevelopmentJson.ParseObject(t.DisclosureJson),
        ["registeredAt"] = t.RegisteredAt.ToString("O"),
        ["updatedAt"] = t.UpdatedAt.ToString("O"),
        ["disabledAt"] = t.DisabledAt?.ToString("O")
    };

    public async Task<JsonObject> ListExternalTargetsAsync(DevelopmentPrincipal auth, CancellationToken ct)
    {
        var settings = await GetSettingsAsync(ct);
        var arr = await ListExternalTargetsArrayAsync(ct);
        return new JsonObject
        {
            ["externalEnabled"] = settings.ExternalEnabled,
            ["targets"] = arr,
            ["count"] = arr.Count,
            ["checkedAt"] = DateTimeOffset.UtcNow.ToString("O")
        };
    }

    public static void ValidateTargetSetting(
        string field,
        string? value,
        IReadOnlyDictionary<string, JsonObject> presetMeta,
        IReadOnlyDictionary<string, JsonObject> externalTargets,
        bool externalEnabled)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        var spec = value.Trim();
        if (spec.StartsWith("local:", StringComparison.Ordinal))
        {
            var preset = spec[6..].Trim();
            if (preset.Length == 0 || !presetMeta.ContainsKey(preset))
                throw new DevelopmentApiException(422, "preset_unavailable", $"{field} local preset '{preset}' is not configured on this router");
            return;
        }
        if (spec.StartsWith("external:", StringComparison.Ordinal))
        {
            ValidateExternalTargetReference(field, spec[9..].Trim(), externalTargets, externalEnabled);
            return;
        }
        if (externalTargets.ContainsKey(spec))
        {
            ValidateExternalTargetReference(field, spec, externalTargets, externalEnabled);
            return;
        }
        if (!presetMeta.ContainsKey(spec))
            throw new DevelopmentApiException(422, "preset_unavailable", $"{field} target '{spec}' is not configured on this router");
    }

    private static void ValidateExternalTargetReference(
        string field, string alias, IReadOnlyDictionary<string, JsonObject> externalTargets, bool externalEnabled)
    {
        if (!externalEnabled)
            throw new DevelopmentApiException(422, "external_disabled", "External student targets are disabled. Enable the router switch explicitly before selecting one.");
        if (alias.Length == 0 || !externalTargets.TryGetValue(alias, out var tgt))
            throw new DevelopmentApiException(422, "external_target_not_registered", $"{field} external target '{alias}' is not registered on this router");
        if (tgt["enabled"] is not JsonValue ev || !ev.TryGetValue<bool>(out var enabled) || !enabled)
            throw new DevelopmentApiException(422, "external_target_disabled", $"{field} external target '{alias}' is disabled");
    }

    private static string ValidateTargetAlias(string? raw)
    {
        var alias = (raw ?? "").Trim();
        if (!TargetAliasRx.IsMatch(alias))
            throw new DevelopmentApiException(400, "invalid_target_alias", "alias must match ^[a-z][a-z0-9_-]{1,63}$");
        return alias;
    }

    private static string ValidateTargetSafeText(string? raw, string field, int maxLen)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0 || s.Length > maxLen || s.Any(c => c < 32) || s.Contains("://") || s.Contains('\\') || s.StartsWith('/'))
            throw new DevelopmentApiException(400, "invalid_target", $"{field} must be a safe bounded identifier, never a URL/command/secret");
        return s;
    }

    private static JsonObject ValidateTargetLimits(JsonNode? node)
    {
        var defaults = new JsonObject
        {
            ["maxRequestsPerRun"] = 24,
            ["maxRequestBytes"] = 8 * 1024 * 1024,
            ["maxResponseBytes"] = 8 * 1024 * 1024,
            ["maxContextTokens"] = 131072,
            ["maxOutputTokens"] = 8192,
            ["maxElapsedSeconds"] = 600,
            ["maxRetries"] = 0
        };
        if (node is null)
            return defaults;
        if (node is not JsonObject obj)
            throw new DevelopmentApiException(400, "invalid_limits", "limits must be an object");
        var result = (JsonObject)defaults.DeepClone();
        foreach (var kv in obj)
        {
            if (!LimitKeyRx.IsMatch(kv.Key) || !defaults.ContainsKey(kv.Key))
                throw new DevelopmentApiException(400, "invalid_limits", $"unknown target limit '{kv.Key}'");
            if (kv.Value is not JsonValue v || !v.TryGetValue<int>(out var n))
                throw new DevelopmentApiException(400, "invalid_limits", $"limit {kv.Key} must be an integer");
            (int Min, int Max) = kv.Key switch
            {
                "maxRequestsPerRun" => (1, 200),
                "maxRequestBytes" => (1024, 64 * 1024 * 1024),
                "maxResponseBytes" => (1024, 64 * 1024 * 1024),
                "maxContextTokens" => (1024, 4_000_000),
                "maxOutputTokens" => (1, 131072),
                "maxElapsedSeconds" => (5, 3600),
                "maxRetries" => (0, 2),
                _ => (0, 0)
            };
            if (n < Min || n > Max)
                throw new DevelopmentApiException(400, "invalid_limits", $"{kv.Key} must be between {Min} and {Max}");
            result[kv.Key] = n;
        }
        return result;
    }

    private static JsonObject ValidateTargetDisclosure(JsonNode? node)
    {
        var defaults = new JsonObject
        {
            ["items"] = new JsonArray("prompts", "filenames", "source_in_read_scope", "tool_outputs", "diagnostics"),
            ["summary"] = "Prompts, approved file-scope filenames/source, tool outputs and diagnostics leave the machine."
        };
        if (node is null)
            return defaults;
        if (node is not JsonObject obj)
            throw new DevelopmentApiException(400, "invalid_disclosure", "disclosure must be an object");
        var result = new JsonObject();
        foreach (var kv in obj)
        {
            if (kv.Key is not ("items" or "summary"))
                throw new DevelopmentApiException(400, "invalid_disclosure", $"unknown disclosure field '{kv.Key}'");
            if (kv.Key == "summary")
            {
                if (kv.Value is not JsonValue sv || !sv.TryGetValue<string>(out var s) || s.Length == 0 || s.Length > 500)
                    throw new DevelopmentApiException(400, "invalid_disclosure", "disclosure.summary must be 1..500 chars");
                result["summary"] = s.Trim();
            }
            else
            {
                if (kv.Value is not JsonArray arr || arr.Count == 0 || arr.Count > 20)
                    throw new DevelopmentApiException(400, "invalid_disclosure", "disclosure.items must be a bounded non-empty list");
                var items = new JsonArray();
                foreach (var item in arr)
                {
                    if (item is not JsonValue iv || !iv.TryGetValue<string>(out var label) || label.Length == 0 || label.Length > 80 ||
                        !Regex.IsMatch(label, @"^[a-z][a-z0-9_ -]{0,79}$"))
                        throw new DevelopmentApiException(400, "invalid_disclosure", "disclosure.items entries must be short safe labels");
                    items.Add(label);
                }
                result["items"] = items;
            }
        }
        if (!result.ContainsKey("items")) result["items"] = defaults["items"]!.DeepClone();
        if (!result.ContainsKey("summary")) result["summary"] = defaults["summary"]!.DeepClone();
        return result;
    }

    public async Task<JsonObject> RegisterExternalTargetAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "external target registration requires local administration");
        foreach (var key in body.Select(kv => kv.Key))
        {
            if (ForbiddenTargetKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                throw new DevelopmentApiException(400, "secret_not_allowed", $"field '{key}' is host-local only and must never be sent to the router");
        }
        var alias = ValidateTargetAlias(body["alias"]?.GetValue<string>());
        var provider = ValidateTargetSafeText(body["provider"]?.GetValue<string>(), "provider", 64);
        var model = ValidateTargetSafeText(body["model"]?.GetValue<string>(), "model", 256);
        bool enabled = body["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var en) && en;
        var limits = ValidateTargetLimits(body["limits"]);
        var disclosure = ValidateTargetDisclosure(body["disclosure"]);
        await TaskGate.WaitAsync(ct);
        try
        {
            var row = await _db.DevelopmentExternalTargets.FirstOrDefaultAsync(t => t.Alias == alias, ct);
            var now = DateTimeOffset.UtcNow;
            if (row is null)
            {
                row = new DevelopmentExternalTarget
                {
                    Alias = alias,
                    RegisteredAt = now,
                    Enabled = enabled,
                    DisabledAt = enabled ? null : now
                };
                _db.DevelopmentExternalTargets.Add(row);
            }
            else
            {
                if (row.Enabled && !enabled) row.DisabledAt = now;
                if (!row.Enabled && enabled) row.DisabledAt = null;
                row.Enabled = enabled;
            }
            row.Provider = provider;
            row.Model = model;
            row.LimitsJson = limits.ToJsonString();
            row.DisclosureJson = disclosure.ToJsonString();
            row.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return new JsonObject { ["target"] = ExternalTargetToJson(row), ["created"] = row.RegisteredAt == now };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> SetExternalTargetEnabledAsync(string alias, bool enabled, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "external target administration requires local administration");
        alias = ValidateTargetAlias(alias);
        await TaskGate.WaitAsync(ct);
        try
        {
            var row = await _db.DevelopmentExternalTargets.FirstOrDefaultAsync(t => t.Alias == alias, ct)
                ?? throw new DevelopmentApiException(404, "target_not_found", $"external target '{alias}' is not registered");
            row.Enabled = enabled;
            row.DisabledAt = enabled ? null : DateTimeOffset.UtcNow;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return new JsonObject { ["target"] = ExternalTargetToJson(row) };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> RemoveExternalTargetAsync(string alias, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "external target administration requires local administration");
        alias = ValidateTargetAlias(alias);
        await TaskGate.WaitAsync(ct);
        try
        {
            var row = await _db.DevelopmentExternalTargets.FirstOrDefaultAsync(t => t.Alias == alias, ct);
            if (row is not null)
            {
                _db.DevelopmentExternalTargets.Remove(row);
                await _db.SaveChangesAsync(ct);
            }
            return new JsonObject { ["removed"] = row is not null, ["alias"] = alias };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    private static JsonObject ConsentToJson(DevelopmentExternalConsent c)
    {
        var now = DateTimeOffset.UtcNow;
        var active = c.RevokedAt is null && (c.ExpiresAt is null || c.ExpiresAt > now);
        return new JsonObject
        {
            ["id"] = c.Id,
            ["projectId"] = c.ProjectId,
            ["alias"] = c.Alias,
            ["provider"] = c.Provider,
            ["model"] = c.Model,
            ["readScope"] = DevelopmentJson.ParseNode(c.ScopeJson) ?? new JsonArray(),
            ["sessionOnly"] = c.SessionOnly,
            ["sessionId"] = c.SessionId,
            ["grantedAt"] = c.GrantedAt.ToString("O"),
            ["expiresAt"] = c.ExpiresAt?.ToString("O"),
            ["active"] = active,
            ["revokedAt"] = c.RevokedAt?.ToString("O"),
            ["revokedReason"] = c.RevokedReason
        };
    }

    public async Task<JsonObject> RegisterExternalConsentAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "external consent registration requires local administration");
        var projectId = RequireProjectId(body["projectId"]?.GetValue<string>());
        var alias = ValidateTargetAlias(body["alias"]?.GetValue<string>());
        var provider = ValidateTargetSafeText(body["provider"]?.GetValue<string>(), "provider", 64);
        var model = ValidateTargetSafeText(body["model"]?.GetValue<string>(), "model", 256);
        Guid? id = null;
        if (body["id"] is JsonValue idv && idv.TryGetValue<string>(out var idStr) && Guid.TryParse(idStr, out var parsedId))
            id = parsedId;
        var target = await _db.DevelopmentExternalTargets.AsNoTracking().FirstOrDefaultAsync(t => t.Alias == alias, ct)
            ?? throw new DevelopmentApiException(422, "external_target_not_registered", $"external target '{alias}' is not registered on this router");
        if (target.Provider != provider || target.Model != model)
            throw new DevelopmentApiException(422, "external_target_mismatch", "consent provider/model must match the registered target alias");
        var scope = ReadStringList(body["scope"], 100, 256, "scope");
        if (scope.Count == 0)
            throw new DevelopmentApiException(400, "scope_required", "consent read scope must contain at least one relative glob");
        foreach (var pat in scope)
        {
            if (pat.StartsWith('/') || pat.StartsWith('\\') || pat.Contains("..") || pat.Contains('\\') || pat.Any(c => c < 32))
                throw new DevelopmentApiException(400, "invalid_scope", $"consent scope pattern '{pat}' is not a safe relative glob");
        }
        bool sessionOnly = body["sessionOnly"] is JsonValue sv && sv.TryGetValue<bool>(out var so) && so;
        Guid? sessionId = null;
        if (body["sessionId"] is JsonValue sidv && sidv.TryGetValue<string>(out var sidStr) && Guid.TryParse(sidStr, out var sid)) sessionId = sid;
        if (sessionOnly && sessionId is null)
            throw new DevelopmentApiException(400, "session_required", "sessionOnly consent requires sessionId");
        if (sessionId is { } checkSid)
        {
            var session = await _db.DevelopmentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == checkSid, ct);
            if (session is null || session.ProjectId != projectId)
                throw new DevelopmentApiException(404, "session_not_found", "session not found in this project");
        }
        DateTimeOffset? expires = null;
        if (body["expiresAt"] is JsonValue ev && ev.TryGetValue<string>(out var exps) && !string.IsNullOrWhiteSpace(exps))
        {
            if (!DateTimeOffset.TryParse(exps, out var parsed))
                throw new DevelopmentApiException(400, "invalid_expiry", "expiresAt must be ISO-8601");
            expires = parsed;
        }
        var scopeJson = DevelopmentJson.Serialize(DevelopmentJson.StringArray(scope));
        await TaskGate.WaitAsync(ct);
        try
        {
            var consentId = id ?? Guid.NewGuid();
            var existing = await _db.DevelopmentExternalConsents.FirstOrDefaultAsync(c => c.Id == consentId, ct);
            if (existing is not null)
            {
                if (existing.ProjectId == projectId && existing.Alias == alias && existing.Provider == provider && existing.Model == model &&
                    existing.ScopeJson == scopeJson && existing.SessionOnly == sessionOnly && existing.SessionId == sessionId && existing.ExpiresAt == expires)
                    return new JsonObject { ["consent"] = ConsentToJson(existing), ["created"] = false };
                throw new DevelopmentApiException(409, "consent_conflict", "consent id already exists with different scope or binding");
            }
            var row = new DevelopmentExternalConsent
            {
                Id = consentId,
                ProjectId = projectId,
                Alias = alias,
                Provider = provider,
                Model = model,
                ScopeJson = scopeJson,
                SessionOnly = sessionOnly,
                SessionId = sessionId,
                GrantedAt = DateTimeOffset.UtcNow,
                ExpiresAt = expires
            };
            _db.DevelopmentExternalConsents.Add(row);
            await _db.SaveChangesAsync(ct);
            return new JsonObject { ["consent"] = ConsentToJson(row), ["created"] = true };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> ListExternalConsentsAsync(string? projectId, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
        {
            if (auth.ProjectId is null)
                throw new DevelopmentApiException(403, "project_scope_denied", "bridge credential has no project scope");
            if (!string.IsNullOrEmpty(projectId) && projectId != auth.ProjectId)
                throw new DevelopmentApiException(403, "project_scope_denied", "bridge credential is not scoped to this project");
            projectId = auth.ProjectId;
        }
        var query = _db.DevelopmentExternalConsents.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(projectId)) query = query.Where(c => c.ProjectId == projectId);
        var rows = (await query.ToListAsync(ct)).OrderByDescending(c => c.GrantedAt).Take(500).ToList();
        var arr = new JsonArray();
        foreach (var c in rows) arr.Add(ConsentToJson(c));
        return new JsonObject { ["consents"] = arr, ["count"] = arr.Count };
    }

    public async Task<JsonObject> GetExternalConsentAsync(Guid id, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var row = await _db.DevelopmentExternalConsents.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "consent_not_found", "consent not found");
        if (!auth.CanAccessProject(row.ProjectId))
            throw new DevelopmentApiException(404, "consent_not_found", "consent not found");
        return new JsonObject { ["consent"] = ConsentToJson(row) };
    }

    public async Task<JsonObject> RevokeExternalConsentAsync(Guid id, JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "external consent revocation requires local administration");
        await TaskGate.WaitAsync(ct);
        try
        {
            var row = await _db.DevelopmentExternalConsents.FirstOrDefaultAsync(c => c.Id == id, ct)
                ?? throw new DevelopmentApiException(404, "consent_not_found", "consent not found");
            if (row.RevokedAt is null)
            {
                row.RevokedAt = DateTimeOffset.UtcNow;
                row.RevokedReason = DevelopmentRedactor.Redact(body["reason"]?.GetValue<string>(), 256) ?? "revoked";
                if (string.IsNullOrWhiteSpace(row.RevokedReason)) row.RevokedReason = "revoked";
                await _db.SaveChangesAsync(ct);
            }
            return new JsonObject { ["consent"] = ConsentToJson(row), ["revoked"] = true };
        }
        finally
        {
            TaskGate.Release();
        }
    }
}
