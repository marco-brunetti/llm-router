using System.Text.Json;
using System.Text.Json.Nodes;

namespace LR.Core.Services.Development;

public sealed class DevelopmentApiException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public object? Details { get; }

    public DevelopmentApiException(int statusCode, string code, string message, object? details = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        Details = details;
    }
}

/// <summary>
/// Effective policy validation/resolution. Mirrors guided/guided_dev/policy.py; the router is
/// authoritative and rejects invalid values server-side. Precedence: built-in defaults -> quality
/// profile defaults -> global -> project -> session -> task; mode/quality first, then profile
/// defaults, then explicit field overrides; hard ceilings and global disable always win.
/// </summary>
public static class DevelopmentPolicy
{
    public const int PolicyVersion = 1;
    public const int CeilingMaxAttempts = 3;
    public const int CeilingTaskDeadlineSeconds = 7200;
    public const int CeilingColdStartAllowanceSeconds = 900;
    public const int CeilingReportLimitBytes = 16384;
    public const int CeilingConcurrentWriters = 1;
    public const int CeilingConcurrentSharedWorkers = 1;

    public static readonly string[] AvailableModes = ["teacher-led"];
    public static readonly string[] UnavailableModes = ["router-led", "local-led"];
    public static readonly string[] Qualities = ["maximum", "balanced", "economy", "custom"];
    public static readonly string[] TeacherEfforts = ["standard", "economy"];
    public static readonly string[] Integrations = ["review-before-apply", "apply-after-review"];
    public static readonly string[] ReviewTriggers =
        ["contract", "slice", "milestone", "failure", "repeated_failure", "risky", "final"];

    private static readonly string[] OverrideFields =
    [
        "mode", "quality", "teacherEffort", "implementationPreset", "fastPreset", "reviewPreset",
        "implementationTarget", "fastTarget", "reviewTarget", "integration",
        "maxAttempts", "taskDeadlineSeconds", "coldStartAllowanceSeconds", "reportLimitBytes",
        "reviewTriggers", "requireReviewBeforeApply", "reportBatchRoutine", "escalateRepeatedFailures"
    ];

    private static readonly string[] GlobalSettingFields =
    [
        "enabled", "defaultMode", "defaultQuality", "defaultTeacherEffort", "implementationPreset", "fastPreset", "reviewPreset",
        "implementationTarget", "fastTarget", "reviewTarget",
        "integration", "maxAttempts", "taskDeadlineSeconds", "coldStartAllowanceSeconds", "reportLimitBytes",
        "reviewTriggers", "requireReviewBeforeApply", "reportBatchRoutine", "escalateRepeatedFailures",
        "evidenceRetentionDays", "allowLanAdmin", "externalEnabled",
        "usageHistoryEnabled", "usageHistoryRetentionDays"
    ];

    private static readonly string[] RoleTargetFields = ["implementationTarget", "fastTarget", "reviewTarget"];
    private static readonly string[] RolePresetFields = ["implementationPreset", "fastPreset", "reviewPreset"];

    private static readonly Dictionary<string, JsonObject> ProfileDefaults = new()
    {
        ["maximum"] = new JsonObject
        {
            ["reviewTriggers"] = new JsonArray("contract", "slice", "failure", "risky", "final"),
            ["requireReviewBeforeApply"] = true,
            ["reportBatchRoutine"] = false,
            ["escalateRepeatedFailures"] = 1
        },
        ["balanced"] = new JsonObject
        {
            ["reviewTriggers"] = new JsonArray("milestone", "failure", "risky", "final"),
            ["requireReviewBeforeApply"] = false,
            ["reportBatchRoutine"] = false,
            ["escalateRepeatedFailures"] = 2
        },
        ["economy"] = new JsonObject
        {
            ["reviewTriggers"] = new JsonArray("milestone", "risky", "final"),
            ["requireReviewBeforeApply"] = false,
            ["reportBatchRoutine"] = true,
            ["escalateRepeatedFailures"] = 2
        },
        ["custom"] = new JsonObject
        {
            ["reviewTriggers"] = new JsonArray("milestone", "failure", "risky", "final"),
            ["requireReviewBeforeApply"] = false,
            ["reportBatchRoutine"] = false,
            ["escalateRepeatedFailures"] = 2
        }
    };

    public static string ValidateMode(JsonNode? node, string where = "mode")
    {
        if (node is null)
            return "teacher-led";
        if (node is not JsonValue v || !v.TryGetValue<string>(out var raw) || string.IsNullOrWhiteSpace(raw))
            throw new DevelopmentApiException(400, "invalid_mode", $"{where} must be a string");
        var s = raw.Trim().ToLowerInvariant();
        if (s is "teacher" or "teacher-led")
            return "teacher-led";
        if (s is "router-led" or "local-led")
            throw new DevelopmentApiException(422, "mode_unavailable", $"{s} is not available in Phase 1; only teacher-led is available");
        throw new DevelopmentApiException(400, "invalid_mode", $"unknown mode '{raw}'; available: teacher-led");
    }

    public static JsonObject ValidateOverrides(JsonNode? node, string scope)
    {
        if (node is null)
            return new JsonObject();
        if (node is not JsonObject obj)
            throw new DevelopmentApiException(400, "invalid_overrides", "overrides must be a JSON object");
        var result = new JsonObject();
        foreach (var kv in obj)
        {
            var key = kv.Key;
            if (!OverrideFields.Contains(key))
                throw new DevelopmentApiException(400, "unknown_field", $"unknown policy field '{key}' in {scope} overrides");
            var value = kv.Value;
            if (value is null)
                continue; // explicit null = inherit/reset this field
            switch (key)
            {
                case "mode":
                    result[key] = ValidateMode(value, $"{scope}.mode");
                    break;
                case "quality":
                    result[key] = ValidateQuality(value);
                    break;
                case "teacherEffort":
                    result[key] = ValidateTeacherEffort(value);
                    break;
                case "implementationPreset":
                case "fastPreset":
                case "reviewPreset":
                    result[key] = ValidatePresetName(value, key);
                    break;
                case "implementationTarget":
                case "fastTarget":
                case "reviewTarget":
                    result[key] = ValidateTargetValue(value, key);
                    break;
                case "integration":
                    if (value is not JsonValue iv || !iv.TryGetValue<string>(out var integration) || !Integrations.Contains(integration))
                        throw new DevelopmentApiException(400, "invalid_integration", $"integration must be one of {string.Join(", ", Integrations)}");
                    result[key] = integration;
                    break;
                case "maxAttempts":
                case "taskDeadlineSeconds":
                case "coldStartAllowanceSeconds":
                case "reportLimitBytes":
                case "escalateRepeatedFailures":
                    result[key] = ValidateIntField(key, value);
                    break;
                case "requireReviewBeforeApply":
                case "reportBatchRoutine":
                    if (value is not JsonValue bv || !bv.TryGetValue<bool>(out var b))
                        throw new DevelopmentApiException(400, "invalid_value", $"{key} must be a boolean");
                    result[key] = b;
                    break;
                case "reviewTriggers":
                    result[key] = ValidateReviewTriggers(value);
                    break;
            }
        }
        return result;
    }

    private static string ValidateQuality(JsonNode node)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var raw) || !Qualities.Contains(raw.Trim().ToLowerInvariant()))
            throw new DevelopmentApiException(400, "invalid_quality", $"quality must be one of {string.Join(", ", Qualities)}");
        return raw.Trim().ToLowerInvariant();
    }

    public static string ValidateTeacherEffort(JsonNode? node)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var raw) || !TeacherEfforts.Contains(raw.Trim().ToLowerInvariant()))
            throw new DevelopmentApiException(400, "invalid_teacher_effort", $"teacherEffort must be one of {string.Join(", ", TeacherEfforts)}");
        return raw.Trim().ToLowerInvariant();
    }

    private static string ValidatePresetName(JsonNode node, string key)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var raw))
            throw new DevelopmentApiException(400, "invalid_preset", $"{key} must be a preset name string or null");
        var s = raw.Trim();
        if (s.Length > 256 || s.Any(c => c < 32))
            throw new DevelopmentApiException(400, "invalid_preset", $"{key} is not a valid preset name");
        if (s.Length == 0)
            throw new DevelopmentApiException(400, "invalid_preset", $"{key} cannot be empty");
        return s;
    }

    private static string ValidateTargetValue(JsonNode node, string key)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var raw))
            throw new DevelopmentApiException(400, "invalid_target", $"{key} must be a target alias string or null");
        var s = raw.Trim();
        if (s.Length == 0 || s.Length > 320 || s.Any(c => c < 32))
            throw new DevelopmentApiException(400, "invalid_target", $"{key} must be a bounded printable target alias");
        if (s.Contains("://") || s.StartsWith('/') || s.StartsWith('\\') || s.Contains("..") || s.Any(char.IsWhiteSpace) || s.Contains('\n'))
            throw new DevelopmentApiException(400, "invalid_target", $"{key} must be a safe target alias or canonical local:/external: identifier, never a URL/command/secret");
        var canonical = System.Text.RegularExpressions.Regex.IsMatch(s, @"^(local|external):[A-Za-z0-9][A-Za-z0-9_.@-]{0,255}$");
        var bare = System.Text.RegularExpressions.Regex.IsMatch(s, @"^[A-Za-z0-9][A-Za-z0-9_.@-]{0,127}$");
        if (!canonical && !bare)
            throw new DevelopmentApiException(400, "invalid_target", $"{key} must be a canonical local:<preset>/external:<alias> or a safe bare alias");
        return s;
    }

    private static int ValidateIntField(string key, JsonNode node)
    {
        if (node is not JsonValue v || !v.TryGetValue<int>(out var n))
        {
            // JsonElement numbers may be long/double; reject non-integral.
            if (node is JsonValue v2 && v2.TryGetValue<long>(out var l) && l <= int.MaxValue && l >= int.MinValue)
                n = (int)l;
            else
                throw new DevelopmentApiException(400, "invalid_value", $"{key} must be an integer");
        }
        int? ceiling = key switch
        {
            "maxAttempts" => CeilingMaxAttempts,
            "taskDeadlineSeconds" => CeilingTaskDeadlineSeconds,
            "coldStartAllowanceSeconds" => CeilingColdStartAllowanceSeconds,
            "reportLimitBytes" => CeilingReportLimitBytes,
            _ => null
        };
        if (ceiling is { } c && n > c)
            throw new DevelopmentApiException(422, "ceiling_exceeded", $"{key} exceeds the enforced ceiling {c}");
        int min = key switch
        {
            "maxAttempts" => 1,
            "taskDeadlineSeconds" => 30,
            "coldStartAllowanceSeconds" => 0,
            "reportLimitBytes" => 512,
            _ => 1
        };
        if (n < min)
            throw new DevelopmentApiException(400, "below_minimum", $"{key} must be at least {min}");
        if (key == "escalateRepeatedFailures" && n > 5)
            throw new DevelopmentApiException(400, "invalid_value", "escalateRepeatedFailures must be between 1 and 5");
        return n;
    }

    private static JsonArray ValidateReviewTriggers(JsonNode node)
    {
        if (node is not JsonArray arr)
            throw new DevelopmentApiException(400, "invalid_value", "reviewTriggers must be a list of strings");
        var seen = new List<string>();
        foreach (var item in arr)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var s) || !ReviewTriggers.Contains(s))
                throw new DevelopmentApiException(400, "invalid_value", "reviewTriggers contains an unknown trigger");
            if (!seen.Contains(s))
                seen.Add(s);
        }
        var outArr = new JsonArray();
        foreach (var s in seen)
            outArr.Add(s);
        return outArr;
    }

    /// <summary>Validate a partial/full settings update body (excluding expectedRevision).</summary>
    public static JsonObject ValidateGlobalUpdate(JsonObject body)
    {
        var result = new JsonObject();
        foreach (var kv in body)
        {
            var key = kv.Key;
            if (key == "expectedRevision")
                continue;
            if (!GlobalSettingFields.Contains(key))
                throw new DevelopmentApiException(400, "unknown_field", $"unknown settings field '{key}'");
            var value = kv.Value;
            if (key == "enabled")
            {
                if (value is not JsonValue ev || !ev.TryGetValue<bool>(out var en))
                    throw new DevelopmentApiException(400, "invalid_value", "enabled must be a boolean");
                result[key] = en;
            }
            else if (key == "defaultMode")
            {
                result[key] = ValidateMode(value, "defaultMode");
            }
            else if (key == "defaultQuality")
            {
                result[key] = ValidateQuality(value ?? throw new DevelopmentApiException(400, "invalid_quality", "defaultQuality is required"));
            }
            else if (key == "defaultTeacherEffort")
            {
                result[key] = ValidateTeacherEffort(value ?? throw new DevelopmentApiException(400, "invalid_teacher_effort", "defaultTeacherEffort is required"));
            }
            else if (key is "implementationPreset" or "fastPreset" or "reviewPreset")
            {
                if (value is null)
                {
                    result[key] = null;
                }
                else
                {
                    if (value is not JsonValue pv || !pv.TryGetValue<string>(out var raw))
                        throw new DevelopmentApiException(400, "invalid_preset", $"{key} must be a string or null");
                    var s = raw.Trim();
                    if (s.Length > 256)
                        throw new DevelopmentApiException(400, "invalid_preset", $"{key} is too long");
                    result[key] = s.Length == 0 ? null : s;
                }
            }
            else if (key is "implementationTarget" or "fastTarget" or "reviewTarget")
            {
                if (value is null)
                    result[key] = null;
                else
                    result[key] = ValidateTargetValue(value, key);
            }
            else if (key == "evidenceRetentionDays")
            {
                if (value is not JsonValue rv || !rv.TryGetValue<int>(out var days) || days < 1 || days > 90)
                    throw new DevelopmentApiException(400, "invalid_value", "evidenceRetentionDays must be 1..90");
                result[key] = days;
            }
            else if (key is "allowLanAdmin" or "externalEnabled" or "usageHistoryEnabled")
            {
                if (value is not JsonValue av || !av.TryGetValue<bool>(out var allow))
                    throw new DevelopmentApiException(400, "invalid_value", $"{key} must be a boolean");
                result[key] = allow;
            }
            else if (key == "usageHistoryRetentionDays")
            {
                if (value is not JsonValue ur || !ur.TryGetValue<int>(out var udays) || udays < 0 || udays > 3650)
                    throw new DevelopmentApiException(400, "invalid_value", "usageHistoryRetentionDays must be 0..3650 (0 = keep until manual deletion)");
                result[key] = udays;
            }
            else
            {
                // Nullable profile-gated fields accept null = use profile default; required policy
                // fields must have valid non-null values.
                bool nullableField = key is "reviewTriggers" or "requireReviewBeforeApply" or "reportBatchRoutine" or "escalateRepeatedFailures";
                if (value is null)
                {
                    if (!nullableField)
                        throw new DevelopmentApiException(400, "invalid_value", $"{key} cannot be null");
                    result[key] = null;
                }
                else if (nullableField || key is "integration" or "maxAttempts" or "taskDeadlineSeconds" or "coldStartAllowanceSeconds" or "reportLimitBytes")
                {
                    var validated = ValidateOverrides(new JsonObject { [key] = value.DeepClone() }, "global");
                    result[key] = validated[key]?.DeepClone();
                }
                else
                {
                    throw new DevelopmentApiException(400, "unknown_field", $"unknown settings field '{key}'");
                }
            }
        }
        if (result.Count == 0)
            throw new DevelopmentApiException(400, "invalid_settings", "settings update must include at least one field");
        return result;
    }

    public static JsonObject GlobalSettingsToLayer(JsonObject stored)
    {
        var layer = new JsonObject();
        var mapping = new (string Src, string Dst)[]
        {
            ("defaultMode", "mode"), ("defaultQuality", "quality"), ("defaultTeacherEffort", "teacherEffort"), ("implementationPreset", "implementationPreset"),
            ("fastPreset", "fastPreset"), ("reviewPreset", "reviewPreset"),
            ("implementationTarget", "implementationTarget"), ("fastTarget", "fastTarget"), ("reviewTarget", "reviewTarget"),
            ("integration", "integration"),
            ("maxAttempts", "maxAttempts"), ("taskDeadlineSeconds", "taskDeadlineSeconds"),
            ("coldStartAllowanceSeconds", "coldStartAllowanceSeconds"), ("reportLimitBytes", "reportLimitBytes"),
            ("reviewTriggers", "reviewTriggers"), ("requireReviewBeforeApply", "requireReviewBeforeApply"),
            ("reportBatchRoutine", "reportBatchRoutine"), ("escalateRepeatedFailures", "escalateRepeatedFailures")
        };
        foreach (var (src, dst) in mapping)
        {
            if (!stored.TryGetPropertyValue(src, out var val) || val is null)
                continue;
            if (src is "fastPreset" or "reviewPreset" or "implementationPreset" or "fastTarget" or "reviewTarget" or "implementationTarget")
            {
                if (val is JsonValue v && v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s))
                    continue;
            }
            layer[dst] = val.DeepClone();
        }
        return ValidateOverrides(layer, "global");
    }

    public static JsonObject Resolve(
        JsonObject? globalLayer,
        JsonObject? projectOverrides,
        JsonObject? sessionOverrides,
        JsonObject? taskOverrides,
        bool featureEnabled,
        IReadOnlySet<string>? availablePresets = null,
        JsonObject? presetMetadata = null,
        bool requirePreset = false,
        IReadOnlyDictionary<string, JsonObject>? externalTargets = null,
        bool externalEnabled = false)
    {
        if (!featureEnabled)
            throw new DevelopmentApiException(403, "feature_disabled", "Guided Development is disabled on this router");

        var layers = new Dictionary<string, JsonObject>
        {
            ["global"] = ValidateOverrides(globalLayer, "global"),
            ["project"] = ValidateOverrides(projectOverrides, "project"),
            ["session"] = ValidateOverrides(sessionOverrides, "session"),
            ["task"] = ValidateOverrides(taskOverrides, "task")
        };

        (string Value, string Source) Pick(string field, string fallback)
        {
            foreach (var scope in new[] { "task", "session", "project", "global" })
            {
                if (layers[scope].TryGetPropertyValue(field, out var v) && v is not null)
                    return (v.GetValue<string>(), scope);
            }
            return (fallback, "builtin");
        }

        var (mode, modeSrc) = Pick("mode", "teacher-led");
        mode = ValidateMode(JsonValue.Create(mode), "mode");
        var (quality, qualitySrc) = Pick("quality", "balanced");
        if (!Qualities.Contains(quality))
            throw new DevelopmentApiException(400, "invalid_quality", $"unknown quality '{quality}'");
        var (teacherEffort, teacherEffortSrc) = Pick("teacherEffort", "standard");
        if (!TeacherEfforts.Contains(teacherEffort))
            throw new DevelopmentApiException(400, "invalid_teacher_effort", $"unknown teacherEffort '{teacherEffort}'");

        var values = new Dictionary<string, JsonNode?>
        {
            ["mode"] = JsonValue.Create(mode),
            ["quality"] = JsonValue.Create(quality),
            ["teacherEffort"] = JsonValue.Create(teacherEffort),
            ["implementationPreset"] = JsonValue.Create("basalt-Agent-Venus-35B-A3B-NVFP4"),
            ["fastPreset"] = null,
            ["reviewPreset"] = null,
            ["implementationTarget"] = null,
            ["fastTarget"] = null,
            ["reviewTarget"] = null,
            ["integration"] = JsonValue.Create("review-before-apply"),
            ["maxAttempts"] = JsonValue.Create(3),
            ["taskDeadlineSeconds"] = JsonValue.Create(1800),
            ["coldStartAllowanceSeconds"] = JsonValue.Create(300),
            ["reportLimitBytes"] = JsonValue.Create(4096),
            ["reviewTriggers"] = null,
            ["requireReviewBeforeApply"] = null,
            ["reportBatchRoutine"] = null,
            ["escalateRepeatedFailures"] = null,
            ["concurrentWriters"] = JsonValue.Create(CeilingConcurrentWriters),
            ["concurrentSharedWorkers"] = JsonValue.Create(CeilingConcurrentSharedWorkers),
            ["workerAgent"] = JsonValue.Create("guided-worker")
        };
        var sources = new Dictionary<string, string>();
        foreach (var key in values.Keys)
            sources[key] = "builtin";
        sources["mode"] = modeSrc;
        sources["quality"] = qualitySrc;
        sources["teacherEffort"] = teacherEffortSrc;

        foreach (var kv in ProfileDefaults[quality])
        {
            values[kv.Key] = kv.Value?.DeepClone();
            sources[kv.Key] = $"profile:{quality}";
        }

        foreach (var scope in new[] { "global", "project", "session", "task" })
        {
            foreach (var kv in layers[scope])
            {
                if (kv.Key is "mode" or "quality" || kv.Value is null)
                    continue;
                values[kv.Key] = kv.Value.DeepClone();
                sources[kv.Key] = scope;
            }
        }

        sources["concurrentWriters"] = "ceiling";
        sources["concurrentSharedWorkers"] = "ceiling";
        sources["maxRepairs"] = "derived";
        sources["workerAgent"] = "ceiling";

        var maxAttempts = values["maxAttempts"]!.GetValue<int>();
        if (maxAttempts > CeilingMaxAttempts)
            throw new DevelopmentApiException(422, "ceiling_exceeded", $"maxAttempts exceeds the enforced ceiling {CeilingMaxAttempts}");

        static int Rank(string s) => s switch
        {
            "task" => 4,
            "session" => 3,
            "project" => 2,
            "global" => 1,
            _ => 0
        };

        JsonObject ResolveLocal(string role, string preset, string source)
        {
            if (string.IsNullOrWhiteSpace(preset))
                throw new DevelopmentApiException(400, "invalid_target", $"{role} target is empty");
            if (availablePresets is not null && !availablePresets.Contains(preset))
                throw new DevelopmentApiException(422, "preset_unavailable",
                    role == "implementation"
                        ? $"implementation preset '{preset}' is not configured on this router"
                        : $"{role} preset '{preset}' is not configured on this router");
            var meta = PresetMetadataLookup(presetMetadata, preset);
            var limits = new JsonObject();
            if (meta["contextSize"] is not null) limits["contextTokens"] = meta["contextSize"]!.DeepClone();
            if (meta["outputLimit"] is not null) limits["outputTokens"] = meta["outputLimit"]!.DeepClone();
            return new JsonObject
            {
                ["role"] = role,
                ["kind"] = "local",
                ["target"] = "local:" + preset,
                ["alias"] = preset,
                ["preset"] = preset,
                ["provider"] = "local-gateway",
                ["model"] = preset,
                ["server"] = meta["serverName"]?.DeepClone(),
                ["available"] = meta["available"] is JsonValue av && av.TryGetValue<bool>(out var avb) ? avb : true,
                ["reason"] = meta["unavailableReason"]?.DeepClone(),
                ["limits"] = limits,
                ["consentRequired"] = false,
                ["disclosure"] = new JsonObject
                {
                    ["requiresConsent"] = false,
                    ["leavesMachine"] = false,
                    ["items"] = new JsonArray()
                },
                ["source"] = source
            };
        }

        JsonObject ResolveExternal(string role, string alias, string source)
        {
            if (!externalEnabled)
                throw new DevelopmentApiException(422, "external_disabled",
                    "External student targets are disabled. Enable them explicitly in local host settings and router settings.");
            if (externalTargets is null || !externalTargets.TryGetValue(alias, out var tgt))
                throw new DevelopmentApiException(422, "external_target_not_registered",
                    $"external target '{alias}' is not registered on this router");
            if (tgt["enabled"] is not JsonValue ev || !ev.TryGetValue<bool>(out var enabled) || !enabled)
                throw new DevelopmentApiException(422, "external_target_disabled",
                    $"external target '{alias}' is disabled");
            var provider = tgt["provider"]?.GetValue<string>() ?? "";
            var model = tgt["model"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
                throw new DevelopmentApiException(422, "external_target_unavailable",
                    $"external target '{alias}' is missing provider/model registration");
            var disclosure = tgt["disclosure"] is JsonObject dobj
                ? (JsonObject)dobj.DeepClone()
                : new JsonObject
                {
                    ["items"] = new JsonArray("prompts", "filenames", "source_in_read_scope", "tool_outputs", "diagnostics"),
                    ["summary"] = "Prompts, approved file scope filenames/source, tool outputs and diagnostics leave the machine."
                };
            disclosure["requiresConsent"] = true;
            disclosure["leavesMachine"] = true;
            return new JsonObject
            {
                ["role"] = role,
                ["kind"] = "external",
                ["target"] = "external:" + alias,
                ["alias"] = alias,
                ["preset"] = null,
                ["provider"] = provider,
                ["model"] = model,
                ["server"] = null,
                ["available"] = true,
                ["reason"] = null,
                ["limits"] = tgt["limits"] is JsonObject limits ? (JsonObject)limits.DeepClone() : new JsonObject(),
                ["consentRequired"] = true,
                ["disclosure"] = disclosure,
                ["source"] = source
            };
        }

        JsonObject ResolveSpec(string role, string spec, string source)
        {
            spec = spec.Trim();
            if (spec.StartsWith("local:", StringComparison.Ordinal))
                return ResolveLocal(role, spec[6..].Trim(), source);
            if (spec.StartsWith("external:", StringComparison.Ordinal))
                return ResolveExternal(role, spec[9..].Trim(), source);
            var isPreset = availablePresets?.Contains(spec) == true;
            var isExternal = externalTargets?.ContainsKey(spec) == true;
            if (isExternal && !isPreset)
                return ResolveExternal(role, spec, source);
            return ResolveLocal(role, spec, source);
        }

        var targets = new Dictionary<string, JsonObject>();
        var canonicalTargets = new Dictionary<string, string>();
        var targetSources = new Dictionary<string, string>();
        var displayedLegacy = new Dictionary<string, string?>();
        var legacySourcesOut = new Dictionary<string, string>();

        void ResolveRole(string role)
        {
            var newField = role + "Target";
            var legacyField = role + "Preset";
            var newVal = values[newField]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(newVal)) newVal = null;
            var legacyVal = values[legacyField]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(legacyVal)) legacyVal = null;
            var newSrc = sources[newField];
            var legacySrc = sources[legacyField];
            bool inherit = role != "implementation" && newVal is null && legacyVal is null;
            JsonObject resolved;
            string canonical;
            string targetSource;
            string? legacyDisplayed;
            string legacySourceOut;
            if (inherit)
            {
                resolved = (JsonObject)targets["implementation"].DeepClone();
                resolved["role"] = role;
                canonical = canonicalTargets["implementation"];
                var implFromNew = targetSources["implementation"] == "new";
                targetSource = implFromNew ? "implementationTarget" : "implementationPreset";
                legacyDisplayed = resolved["kind"]!.GetValue<string>() == "local" ? resolved["preset"]?.GetValue<string>() : null;
                legacySourceOut = implFromNew ? "implementationTarget" : "implementationPreset";
            }
            else
            {
                bool chooseNew = newVal is not null && Rank(newSrc) >= Rank(legacySrc);
                string spec;
                string usedSource;
                if (chooseNew)
                {
                    spec = newVal!;
                    usedSource = newSrc;
                }
                else if (legacyVal is not null)
                {
                    spec = "local:" + legacyVal;
                    usedSource = legacySrc;
                }
                else if (newVal is not null)
                {
                    spec = newVal;
                    usedSource = newSrc;
                }
                else
                {
                    throw new DevelopmentApiException(422, "implementation_preset_required",
                        "select an implementation preset or target before activating guided mode");
                }
                resolved = ResolveSpec(role, spec, usedSource);
                canonical = resolved["target"]!.GetValue<string>();
                targetSource = chooseNew ? "new" : "legacy";
                legacyDisplayed = resolved["kind"]!.GetValue<string>() == "local" ? resolved["preset"]?.GetValue<string>() : null;
                legacySourceOut = chooseNew ? usedSource : usedSource;
            }
            targets[role] = resolved;
            canonicalTargets[role] = canonical;
            targetSources[role] = targetSource;
            displayedLegacy[role] = legacyDisplayed;
            legacySourcesOut[role] = legacySourceOut;
        }

        ResolveRole("implementation");
        if (targets["implementation"]["target"] is null)
            throw new DevelopmentApiException(422, "implementation_preset_required",
                "select an implementation preset or target before activating guided mode");
        ResolveRole("fast");
        ResolveRole("review");

        var result = new JsonObject
        {
            ["policyVersion"] = PolicyVersion,
            ["mode"] = mode,
            ["quality"] = quality,
            ["teacherEffort"] = teacherEffort,
            ["implementationPreset"] = displayedLegacy["implementation"] is { } ip ? JsonValue.Create(ip) : null,
            ["fastPreset"] = displayedLegacy["fast"] is { } fp ? JsonValue.Create(fp) : null,
            ["reviewPreset"] = displayedLegacy["review"] is { } rp ? JsonValue.Create(rp) : null,
            ["implementationTarget"] = canonicalTargets["implementation"],
            ["fastTarget"] = canonicalTargets["fast"],
            ["reviewTarget"] = canonicalTargets["review"],
            ["integration"] = values["integration"]?.DeepClone(),
            ["maxAttempts"] = maxAttempts,
            ["maxRepairs"] = Math.Max(0, maxAttempts - 1),
            ["taskDeadlineSeconds"] = values["taskDeadlineSeconds"]!.GetValue<int>(),
            ["coldStartAllowanceSeconds"] = values["coldStartAllowanceSeconds"]!.GetValue<int>(),
            ["reportLimitBytes"] = values["reportLimitBytes"]!.GetValue<int>(),
            ["reviewTriggers"] = values["reviewTriggers"]?.DeepClone() ?? new JsonArray(),
            ["requireReviewBeforeApply"] = values["requireReviewBeforeApply"]?.GetValue<bool>() ?? false,
            ["reportBatchRoutine"] = values["reportBatchRoutine"]?.GetValue<bool>() ?? false,
            ["escalateRepeatedFailures"] = values["escalateRepeatedFailures"]?.GetValue<int>() ?? 2,
            ["concurrentWriters"] = CeilingConcurrentWriters,
            ["concurrentSharedWorkers"] = CeilingConcurrentSharedWorkers,
            ["workerAgent"] = "guided-worker",
            ["targets"] = new JsonObject
            {
                ["implementation"] = targets["implementation"].DeepClone(),
                ["fast"] = targets["fast"].DeepClone(),
                ["review"] = targets["review"].DeepClone()
            }
        };
        foreach (var role in new[] { "implementation", "fast", "review" })
        {
            sources[role + "Target"] = targets[role]["source"]!.GetValue<string>();
            var legacyKey = role + "Preset";
            var local = targets[role]["kind"]!.GetValue<string>() == "local";
            sources[legacyKey] = legacySourcesOut[role];
            if (local) values[legacyKey] = JsonValue.Create(targets[role]["preset"]!.GetValue<string>());
            else values[legacyKey] = null;
        }
        sources["implementationPreset"] = legacySourcesOut["implementation"];
        sources["fastPreset"] = legacySourcesOut["fast"];
        sources["reviewPreset"] = legacySourcesOut["review"];
        sources["implementationTarget"] = targetSources["implementation"] == "new"
            ? targets["implementation"]["source"]!.GetValue<string>()
            : (targetSources["implementation"] == "legacy" ? targets["implementation"]["source"]!.GetValue<string>() : "builtin");
        sources["fastTarget"] = strictInheritSource("fast");
        sources["reviewTarget"] = strictInheritSource("review");
        string strictInheritSource(string role)
        {
            if (targetSources[role] == "new" || targetSources[role] == "legacy")
                return targets[role]["source"]!.GetValue<string>();
            return targets[role]["kind"]!.GetValue<string>() == "external" || targetSources["implementation"] == "new"
                ? "implementationTarget"
                : "implementationPreset";
        }

        var sourcesObj = new JsonObject();
        foreach (var kv in sources)
            sourcesObj[kv.Key] = kv.Value;
        result["sources"] = sourcesObj;
        result["ceilings"] = new JsonObject
        {
            ["maxAttempts"] = CeilingMaxAttempts,
            ["maxRepairs"] = 2,
            ["taskDeadlineSeconds"] = CeilingTaskDeadlineSeconds,
            ["coldStartAllowanceSeconds"] = CeilingColdStartAllowanceSeconds,
            ["reportLimitBytes"] = CeilingReportLimitBytes,
            ["concurrentWriters"] = CeilingConcurrentWriters,
            ["concurrentSharedWorkers"] = CeilingConcurrentSharedWorkers
        };
        result["enforced"] = new JsonObject
        {
            ["wall_time"] = "Task deadline and process-group cancellation are enforced by the local bridge and router controls.",
            ["attempts"] = "Total attempts including the initial run are enforced (ceiling 3; at most 2 repairs).",
            ["tokens"] = "Usage is reported separately for local student, external student and teacher roles; tokens are not a hard cap.",
            ["teacher_usage"] = "Teacher usage is user-reported or imported from a validated fixture; automatic client adapters are not enabled until counter semantics are verified.",
            ["report_limit"] = "Automatic report size is enforced locally; larger evidence requires explicit paged requests.",
            ["capacity"] = "One writer per workspace is enforced; local inference also uses shared-server capacity leases while external targets use independent bounded provider capacity."
        };
        var modes = new JsonArray();
        foreach (var m in AvailableModes) modes.Add(m);
        var unavailable = new JsonArray();
        foreach (var m in UnavailableModes) unavailable.Add(m);
        var qs = new JsonArray();
        foreach (var q in Qualities) qs.Add(q);
        result["availableModes"] = modes;
        result["unavailableModes"] = unavailable;
        result["availableQualities"] = qs;
        var tes = new JsonArray();
        foreach (var te in TeacherEfforts) tes.Add(te);
        result["availableTeacherEfforts"] = tes;
        result["teacherUsage"] = "unknown unless supplied by the client";
        result["externalEnabled"] = externalEnabled;
        if (presetMetadata is not null)
            result["presetMetadata"] = presetMetadata.DeepClone();
        return result;
    }

    public static JsonObject PresetMetadataLookup(JsonObject? metadata, string? preset)
    {
        if (metadata is null || string.IsNullOrWhiteSpace(preset))
            return new JsonObject();
        if (metadata.TryGetPropertyValue(preset, out var node) && node is JsonObject direct)
            return (JsonObject)direct.DeepClone();
        foreach (var kv in metadata)
        {
            if (kv.Value is JsonObject obj && obj["name"] is JsonValue nv && nv.TryGetValue<string>(out var name) &&
                string.Equals(name, preset, StringComparison.Ordinal))
                return (JsonObject)obj.DeepClone();
        }
        return new JsonObject();
    }

    public static JsonNode? GetField(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var v) ? v : null;

    public static JsonObject ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new JsonObject();
        try
        {
            var node = JsonNode.Parse(json);
            return node as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }
}
