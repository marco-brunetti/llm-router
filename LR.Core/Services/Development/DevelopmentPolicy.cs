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
    public static readonly string[] Integrations = ["review-before-apply", "apply-after-review"];
    public static readonly string[] ReviewTriggers =
        ["contract", "slice", "milestone", "failure", "repeated_failure", "risky", "final"];

    private static readonly string[] OverrideFields =
    [
        "mode", "quality", "implementationPreset", "fastPreset", "reviewPreset", "integration",
        "maxAttempts", "taskDeadlineSeconds", "coldStartAllowanceSeconds", "reportLimitBytes",
        "reviewTriggers", "requireReviewBeforeApply", "reportBatchRoutine", "escalateRepeatedFailures"
    ];

    private static readonly string[] GlobalSettingFields =
    [
        "enabled", "defaultMode", "defaultQuality", "implementationPreset", "fastPreset", "reviewPreset",
        "integration", "maxAttempts", "taskDeadlineSeconds", "coldStartAllowanceSeconds", "reportLimitBytes",
        "reviewTriggers", "requireReviewBeforeApply", "reportBatchRoutine", "escalateRepeatedFailures",
        "evidenceRetentionDays", "allowLanAdmin"
    ];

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
                case "implementationPreset":
                case "fastPreset":
                case "reviewPreset":
                    result[key] = ValidatePresetName(value, key);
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
            else if (key == "evidenceRetentionDays")
            {
                if (value is not JsonValue rv || !rv.TryGetValue<int>(out var days) || days < 1 || days > 90)
                    throw new DevelopmentApiException(400, "invalid_value", "evidenceRetentionDays must be 1..90");
                result[key] = days;
            }
            else if (key == "allowLanAdmin")
            {
                if (value is not JsonValue av || !av.TryGetValue<bool>(out var allow))
                    throw new DevelopmentApiException(400, "invalid_value", "allowLanAdmin must be a boolean");
                result[key] = allow;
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
            ("defaultMode", "mode"), ("defaultQuality", "quality"), ("implementationPreset", "implementationPreset"),
            ("fastPreset", "fastPreset"), ("reviewPreset", "reviewPreset"), ("integration", "integration"),
            ("maxAttempts", "maxAttempts"), ("taskDeadlineSeconds", "taskDeadlineSeconds"),
            ("coldStartAllowanceSeconds", "coldStartAllowanceSeconds"), ("reportLimitBytes", "reportLimitBytes"),
            ("reviewTriggers", "reviewTriggers"), ("requireReviewBeforeApply", "requireReviewBeforeApply"),
            ("reportBatchRoutine", "reportBatchRoutine"), ("escalateRepeatedFailures", "escalateRepeatedFailures")
        };
        foreach (var (src, dst) in mapping)
        {
            if (!stored.TryGetPropertyValue(src, out var val) || val is null)
                continue;
            if (src is "fastPreset" or "reviewPreset" or "implementationPreset")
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
        bool requirePreset = false)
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

        var values = new Dictionary<string, JsonNode?>
        {
            ["mode"] = JsonValue.Create(mode),
            ["quality"] = JsonValue.Create(quality),
            ["implementationPreset"] = JsonValue.Create("basalt-Agent-Venus-35B-A3B-NVFP4"),
            ["fastPreset"] = null,
            ["reviewPreset"] = null,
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

        foreach (var role in new[] { "fastPreset", "reviewPreset" })
        {
            if (values[role] is null || string.IsNullOrWhiteSpace(values[role]!.GetValue<string>()))
            {
                values[role] = values["implementationPreset"]?.DeepClone();
                sources[role] = "implementationPreset";
            }
        }
        if (values["implementationPreset"] is null || string.IsNullOrWhiteSpace(values["implementationPreset"]?.GetValue<string>()))
            values["implementationPreset"] = null;
        var presetName = values["implementationPreset"]?.GetValue<string>();
        if ((availablePresets is not null || requirePreset) && string.IsNullOrWhiteSpace(presetName))
            throw new DevelopmentApiException(422, "implementation_preset_required", "select an implementation preset before activating guided mode");
        if (availablePresets is not null && !string.IsNullOrEmpty(presetName))
        {
            if (!availablePresets.Contains(presetName))
                throw new DevelopmentApiException(422, "preset_unavailable", $"implementation preset '{presetName}' is not configured on this router");
            foreach (var role in new[] { "fastPreset", "reviewPreset" })
            {
                var n = values[role]?.GetValue<string>();
                if (!string.IsNullOrEmpty(n) && !availablePresets.Contains(n))
                    throw new DevelopmentApiException(422, "preset_unavailable", $"{role} '{n}' is not configured on this router");
            }
        }

        var result = new JsonObject
        {
            ["policyVersion"] = PolicyVersion,
            ["mode"] = mode,
            ["quality"] = quality,
            ["implementationPreset"] = values["implementationPreset"]?.DeepClone(),
            ["fastPreset"] = values["fastPreset"]?.DeepClone(),
            ["reviewPreset"] = values["reviewPreset"]?.DeepClone(),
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
            ["workerAgent"] = "guided-worker"
        };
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
            ["tokens"] = "Local token usage is reported from worker events when the provider supplies it; it is not a hard token cap.",
            ["teacher_usage"] = "Native teacher-client usage is unknown unless the client supplies it; no savings are invented.",
            ["report_limit"] = "Automatic report size is enforced locally; larger evidence requires explicit paged requests.",
            ["capacity"] = "One writer per workspace and one worker per shared Basalt server are enforced with expiring router leases."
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
        result["teacherUsage"] = "unknown unless supplied by the client";
        if (presetMetadata is not null)
            result["presetMetadata"] = presetMetadata.DeepClone();
        return result;
    }

    public static JsonObject PresetMetadataLookup(JsonObject? metadata, string? preset)
    {
        if (metadata is not null && !string.IsNullOrWhiteSpace(preset) &&
            metadata.TryGetPropertyValue(preset, out var node) && node is JsonObject obj)
            return (JsonObject)obj.DeepClone();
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
