using System.Globalization;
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
/// Phase 1.5: durable per-attempt accounting, teacher usage, matched baselines, savings math,
/// optional cost estimates and retention. All responses contain opaque IDs and counters only;
/// prompts, source, paths, guidance, error text and secrets are never exposed here.
/// </summary>
public sealed partial class DevelopmentService
{
    public const int UsageMappingVersion = 1;
    public const string UsageMappingName = "usage-mapping-v1";

    private static readonly Regex SafeTokenRx = new(@"^[A-Za-z0-9][A-Za-z0-9_.:@-]{0,127}$", RegexOptions.Compiled);
    private static readonly Regex SimpleLabelRx = new(@"^[A-Za-z0-9][A-Za-z0-9_.:@ /-]{0,159}$", RegexOptions.Compiled);
    private static readonly HashSet<string> MeasuredUsageSources = new(StringComparer.Ordinal)
    {
        "worker_events", "external_provider_trace", "gateway_trace"
    };
    private static readonly HashSet<string> TeacherCompleteness = new(StringComparer.Ordinal)
    {
        "complete", "partial", "mixed", "reset", "incomplete"
    };
    private static readonly HashSet<string> ConversationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "prompt", "prompts", "messages", "message", "content", "text", "transcript", "conversation",
        "response", "completion", "completions", "code", "diff", "source_code", "tool_output", "tool_outputs"
    };

    // ==================== USAGE MAPPING ====================

    private sealed class UsageMap
    {
        public long? Input;
        public long? Output;
        public long? Reasoning;
        public long? CacheRead;
        public long? CacheWrite;
        public long? Total;
        public long? ProvidedTotal;
        public string Source = "none";
        public string Status = "missing";
        public bool LegacyPartial;
        public bool ExcludedFromVerified;
    }

    private static bool TryReadCounter(JsonObject obj, string key, out long? value)
    {
        value = null;
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
            return true;
        if (node is not JsonValue jv)
            return false;
        if (jv.TryGetValue<long>(out var l))
        {
            if (l < 0) return false;
            value = l;
            return true;
        }
        if (jv.TryGetValue<double>(out var d))
        {
            if (double.IsNaN(d) || double.IsInfinity(d) || d < 0 || Math.Truncate(d) != d) return false;
            value = (long)d;
            return true;
        }
        return false;
    }

    private static string SafeTrim(string? value, int maxLen)
    {
        var s = (value ?? string.Empty).Trim();
        if (s.Length > maxLen) s = s[..maxLen];
        return s;
    }

    private static UsageMap MapUsageObject(JsonObject? usage, bool legacySummary, bool parseFailed)
    {
        var map = new UsageMap
        {
            LegacyPartial = legacySummary,
            ExcludedFromVerified = legacySummary,
            Source = legacySummary ? "legacy_task_summary" : "none",
            Status = legacySummary ? "partial" : "missing"
        };
        if (parseFailed)
        {
            map.Status = "malformed";
            map.Source = legacySummary ? "legacy_task_summary" : "malformed";
            return map;
        }
        if (usage is null)
            return map;
        var source = "unknown";
        if (usage.TryGetPropertyValue("source", out var srcNode) && srcNode is JsonValue sv && sv.TryGetValue<string>(out var rawSrc))
            source = SafeTrim(rawSrc, 64);
        if (string.IsNullOrEmpty(source))
            source = "unknown";
        map.Source = legacySummary ? "legacy_task_summary" : source;

        bool bad = false;
        if (!TryReadCounter(usage, "input", out var input)) bad = true;
        if (!TryReadCounter(usage, "output", out var output)) bad = true;
        if (!TryReadCounter(usage, "reasoning", out var reasoning)) bad = true;
        if (!TryReadCounter(usage, "cacheRead", out var cacheRead)) bad = true;
        if (!TryReadCounter(usage, "cacheWrite", out var cacheWrite)) bad = true;
        if (!TryReadCounter(usage, "total", out var total)) bad = true;
        if (bad)
        {
            map.Status = "malformed";
            return map;
        }
        map.Input = input;
        map.Output = output;
        map.Reasoning = reasoning;
        map.CacheRead = cacheRead;
        map.CacheWrite = cacheWrite;
        map.ProvidedTotal = total;
        map.Total = total;

        if (legacySummary)
        {
            if (input.HasValue && output.HasValue)
            {
                var computed = input.Value + output.Value;
                if (total.HasValue && total.Value != computed)
                {
                    map.Status = "malformed";
                    map.Total = null;
                    return map;
                }
                map.Total = computed;
            }
            else if (input.HasValue || output.HasValue)
            {
                map.Total = null;
            }
            map.Status = "partial";
            return map;
        }

        bool markedPartial = usage.TryGetPropertyValue("partial", out var partialNode) && partialNode is JsonValue pv && pv.TryGetValue<bool>(out var pb) && pb;
        if (!input.HasValue && !output.HasValue)
        {
            if (total.HasValue || reasoning.HasValue || cacheRead.HasValue || cacheWrite.HasValue)
                map.Status = "partial";
            else
                map.Status = source == "unavailable" ? "unavailable" : "missing";
            return map;
        }
        if (!input.HasValue || !output.HasValue)
        {
            map.Status = "partial";
            map.Total = total;
            return map;
        }
        var computedTotal = input.Value + output.Value;
        if (total.HasValue && total.Value != computedTotal)
        {
            map.Status = "malformed";
            map.Total = null;
            return map;
        }
        map.Total = computedTotal;
        if (markedPartial || !MeasuredUsageSources.Contains(source))
            map.Status = "partial";
        else
            map.Status = "measured";
        return map;
    }

    private static (JsonNode? Node, bool Failed) ParseStoredUsage(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return (null, false);
        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonObject)
                return (node, false);
            return (null, true);
        }
        catch
        {
            return (null, true);
        }
    }

    private static (JsonNode? Node, bool Failed) ParseStoredUsage(JsonObject? obj)
    {
        return (obj?.DeepClone(), false);
    }

    private static string UsageDedupKey(string routerId, string projectId, Guid? sessionId, Guid taskId, int attemptNumber) =>
        $"u1:{routerId}:{projectId}:{sessionId?.ToString("N") ?? "nosession"}:{taskId:N}:{attemptNumber}";

    private static string LegacyUsageDedupKey(string routerId, string projectId, Guid? sessionId, Guid taskId) =>
        $"u1:{routerId}:{projectId}:{sessionId?.ToString("N") ?? "nosession"}:{taskId:N}:legacy";

    private static string AttemptOutcome(string state, bool? taskSuccess, bool? processSuccess)
    {
        var s = (state ?? "unknown").ToLowerInvariant();
        if (s == "completed")
        {
            if (taskSuccess == true) return "passed";
            if (taskSuccess == false) return "failed";
            return "unknown";
        }
        if (s is "failed" or "blocked" or "cancelled" or "interrupted" or "conflict")
            return s;
        return "unknown";
    }

    private static string DefaultRole(DevelopmentTask task) =>
        task.Kind switch { "review" => "review", "inspect" => "fast", _ => "implementation" };

    private DevelopmentUsageRecord BuildUsageRecord(
        string routerId,
        DevelopmentTask task,
        DevelopmentTaskAttempt attempt,
        JsonNode? usageNode,
        bool parseFailed,
        DateTimeOffset now,
        string provenance,
        string dedupKey)
    {
        var map = MapUsageObject(usageNode as JsonObject, legacySummary: false, parseFailed);
        var snap = DevelopmentJson.ParseObject(attempt.TargetSnapshotJson);
        var targetKind = attempt.TargetKind ?? snap["kind"]?.GetValue<string?>() ?? "local";
        if (targetKind is not ("local" or "external")) targetKind = "local";
        var alias = attempt.TargetAlias ?? snap["alias"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(alias))
            alias = targetKind == "local" ? attempt.WorkerPreset : null;
        var provider = attempt.Provider ?? snap["provider"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(provider) && targetKind == "local") provider = "local-gateway";
        var model = attempt.Model ?? snap["model"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(model))
            model = attempt.WorkerPreset ?? alias;
        var workerPreset = attempt.WorkerPreset ?? snap["preset"]?.GetValue<string?>() ?? (targetKind == "local" ? model : null);
        var started = attempt.StartedAt == default ? now : attempt.StartedAt.ToUniversalTime();
        var completed = (attempt.CompletedAt ?? attempt.CreatedAt).ToUniversalTime();
        if (completed == default) completed = now;
        return new DevelopmentUsageRecord
        {
            RouterId = routerId,
            DedupKey = dedupKey,
            ProjectId = task.ProjectId,
            SessionId = task.SessionId,
            TaskId = task.Id,
            ParentTaskId = task.ParentTaskId,
            AttemptNumber = attempt.AttemptNumber,
            AttemptId = attempt.Id,
            TaskKind = SafeTrim(task.Kind, 32),
            AttemptRole = SafeTrim(attempt.AttemptRole ?? DefaultRole(task), 32),
            State = SafeTrim(attempt.State, 32),
            Outcome = AttemptOutcome(attempt.State, attempt.TaskSuccess, attempt.ProcessSuccess),
            Mode = SafeTrim(task.Mode ?? "teacher-led", 64),
            Quality = SafeTrim(task.Quality ?? "balanced", 64),
            TargetKind = targetKind,
            TargetAlias = string.IsNullOrWhiteSpace(alias) ? null : SafeTrim(alias, 128),
            Provider = string.IsNullOrWhiteSpace(provider) ? null : SafeTrim(provider, 64),
            Model = string.IsNullOrWhiteSpace(model) ? null : SafeTrim(model, 256),
            WorkerPreset = string.IsNullOrWhiteSpace(workerPreset) ? null : SafeTrim(workerPreset, 256),
            UsageMappingVersion = UsageMappingVersion,
            RawInput = map.Input,
            RawOutput = map.Output,
            RawReasoning = map.Reasoning,
            RawCacheRead = map.CacheRead,
            RawCacheWrite = map.CacheWrite,
            TotalTokens = map.Total,
            UsageSource = SafeTrim(map.Source, 64),
            FailureCategory = string.IsNullOrWhiteSpace(attempt.FailureCategory) ? null : SafeTrim(attempt.FailureCategory, 64),
            RecoveredFromAttempt = attempt.RecoveredFromAttempt,
            UsageStatus = map.Status,
            LegacyPartial = map.LegacyPartial,
            ExcludedFromVerified = map.ExcludedFromVerified,
            Synthetic = attempt.Synthetic,
            Provenance = provenance,
            StartedAt = started,
            CompletedAt = completed,
            DurationMs = attempt.DurationMs,
            RecordedAt = now
        };
    }

    private DevelopmentUsageRecord BuildLegacyUsageRecord(
        string routerId, DevelopmentTask task, JsonNode? usageNode, bool parseFailed, DateTimeOffset now)
    {
        var map = MapUsageObject(usageNode as JsonObject, legacySummary: true, parseFailed);
        var policy = DevelopmentJson.ParseObject(task.PolicySnapshotJson);
        var targets = policy["targets"] as JsonObject;
        var impl = targets?["implementation"] as JsonObject;
        var targetKind = impl?["kind"]?.GetValue<string?>() ?? "local";
        if (targetKind is not ("local" or "external")) targetKind = "local";
        var alias = impl?["alias"]?.GetValue<string?>();
        var provider = impl?["provider"]?.GetValue<string?>() ?? (targetKind == "local" ? "local-gateway" : null);
        var model = impl?["model"]?.GetValue<string?>() ?? impl?["preset"]?.GetValue<string?>();
        return new DevelopmentUsageRecord
        {
            RouterId = routerId,
            DedupKey = LegacyUsageDedupKey(routerId, task.ProjectId, task.SessionId, task.Id),
            ProjectId = task.ProjectId,
            SessionId = task.SessionId,
            TaskId = task.Id,
            ParentTaskId = task.ParentTaskId,
            AttemptNumber = 0,
            AttemptId = null,
            TaskKind = SafeTrim(task.Kind, 32),
            AttemptRole = SafeTrim(DefaultRole(task), 32),
            State = SafeTrim(task.State, 32),
            Outcome = AttemptOutcome(task.State, task.State == "completed" ? true : null, null),
            Mode = SafeTrim(task.Mode ?? "teacher-led", 64),
            Quality = SafeTrim(task.Quality ?? "balanced", 64),
            TargetKind = targetKind,
            TargetAlias = string.IsNullOrWhiteSpace(alias) ? null : SafeTrim(alias, 128),
            Provider = string.IsNullOrWhiteSpace(provider) ? null : SafeTrim(provider, 64),
            Model = string.IsNullOrWhiteSpace(model) ? null : SafeTrim(model, 256),
            WorkerPreset = targetKind == "local" && !string.IsNullOrWhiteSpace(model) ? SafeTrim(model, 256) : null,
            UsageMappingVersion = UsageMappingVersion,
            RawInput = map.Input,
            RawOutput = map.Output,
            RawReasoning = map.Reasoning,
            RawCacheRead = map.CacheRead,
            RawCacheWrite = map.CacheWrite,
            TotalTokens = map.Total,
            UsageSource = "legacy_task_summary",
            UsageStatus = map.Status,
            LegacyPartial = true,
            ExcludedFromVerified = true,
            Synthetic = false,
            Provenance = "legacy_task_summary",
            StartedAt = (task.StartedAt ?? task.CreatedAt).ToUniversalTime(),
            CompletedAt = (task.CompletedAt ?? task.UpdatedAt).ToUniversalTime(),
            DurationMs = null,
            RecordedAt = now
        };
    }

    private static string? StatusOrNull(JsonNode? node, string? key)
    {
        if (node is JsonObject obj && obj.TryGetPropertyValue(key, out var val) && val is JsonValue v && v.TryGetValue<string>(out var s))
            return s;
        return null;
    }

    private JsonObject UsageRecordToJson(DevelopmentUsageRecord r) => new()
    {
        ["id"] = r.Id,
        ["routerId"] = r.RouterId,
        ["projectId"] = r.ProjectId,
        ["sessionId"] = r.SessionId,
        ["taskId"] = r.TaskId,
        ["parentTaskId"] = r.ParentTaskId,
        ["attemptNumber"] = r.AttemptNumber,
        ["attemptId"] = r.AttemptId,
        ["taskKind"] = r.TaskKind,
        ["attemptRole"] = r.AttemptRole,
        ["state"] = r.State,
        ["outcome"] = r.Outcome,
        ["mode"] = r.Mode,
        ["quality"] = r.Quality,
        ["targetKind"] = r.TargetKind,
        ["targetAlias"] = r.TargetAlias,
        ["provider"] = r.Provider,
        ["model"] = r.Model,
        ["workerPreset"] = r.WorkerPreset,
        ["usageMappingVersion"] = r.UsageMappingVersion,
        ["input"] = r.RawInput,
        ["output"] = r.RawOutput,
        ["reasoning"] = r.RawReasoning,
        ["cacheRead"] = r.RawCacheRead,
        ["cacheWrite"] = r.RawCacheWrite,
        ["total"] = r.TotalTokens,
        ["usageSource"] = r.UsageSource,
        ["failureCategory"] = r.FailureCategory,
        ["recoveredFromAttempt"] = r.RecoveredFromAttempt,
        ["usageStatus"] = r.UsageStatus,
        ["legacyPartial"] = r.LegacyPartial,
        ["excludedFromVerified"] = r.ExcludedFromVerified,
        ["synthetic"] = r.Synthetic,
        ["provenance"] = r.Provenance,
        ["startedAt"] = r.StartedAt.ToUniversalTime().ToString("O"),
        ["completedAt"] = r.CompletedAt?.ToUniversalTime().ToString("O"),
        ["recordedAt"] = r.RecordedAt.ToUniversalTime().ToString("O"),
        ["durationMs"] = r.DurationMs
    };

    private async Task<DevelopmentUsageRecord?> EnsureUsageRecordForExistingAttemptAsync(
        DevelopmentTask task, DevelopmentTaskAttempt attempt, DevelopmentSettings settings, CancellationToken ct)
    {
        if (!settings.UsageHistoryEnabled || attempt.UsageHistorySuppressed)
            return null;
        var routerId = string.IsNullOrWhiteSpace(settings.RouterId) ? (await GetSettingsAsync(ct)).RouterId : settings.RouterId;
        var dedup = UsageDedupKey(routerId, task.ProjectId, task.SessionId, task.Id, attempt.AttemptNumber);
        var existing = await _db.DevelopmentUsageRecords.FirstOrDefaultAsync(r => r.DedupKey == dedup, ct);
        if (existing is not null)
        {
            if (attempt.UsageRecordId is null)
            {
                attempt.UsageRecordId = existing.Id;
                await _db.SaveChangesAsync(ct);
            }
            return existing;
        }
        var (node, failed) = ParseStoredUsage(attempt.UsageJson);
        var record = BuildUsageRecord(routerId, task, attempt, node, failed, DateTimeOffset.UtcNow, "attempt_submission", dedup);
        _db.DevelopmentUsageRecords.Add(record);
        attempt.UsageRecordId = record.Id;
        await _db.SaveChangesAsync(ct);
        return record;
    }

    // ==================== RANGE / FILTERS / SHARED CONTEXT ====================

    private sealed class RangeInfo
    {
        public string Kind { get; init; } = "30d";
        public DateTimeOffset From { get; init; }
        public DateTimeOffset To { get; init; }
    }

    private static RangeInfo ParseRangeQuery(string? range, string? from, string? to, DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var kind = string.IsNullOrWhiteSpace(range)
            ? (!string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to) ? "custom" : "30d")
            : range.Trim().ToLowerInvariant();
        switch (kind)
        {
            case "today":
                return new RangeInfo { Kind = "today", From = today, To = today.AddDays(1) };
            case "7d":
                return new RangeInfo { Kind = "7d", From = today.AddDays(-6), To = today.AddDays(1) };
            case "30d":
                return new RangeInfo { Kind = "30d", From = today.AddDays(-29), To = today.AddDays(1) };
            case "all":
                return new RangeInfo { Kind = "all", From = DateTimeOffset.UnixEpoch, To = now.AddDays(1) };
            case "custom":
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                    throw new DevelopmentApiException(400, "invalid_range", "custom range requires from and to (ISO-8601 UTC)");
                if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start))
                    throw new DevelopmentApiException(400, "invalid_range", "from must be an ISO-8601 timestamp");
                if (!DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var end))
                    throw new DevelopmentApiException(400, "invalid_range", "to must be an ISO-8601 timestamp");
                if (to.Trim().Length == 10)
                    end = end.AddDays(1);
                start = start.ToUniversalTime();
                end = end.ToUniversalTime();
                if (end <= start)
                    throw new DevelopmentApiException(400, "invalid_range", "to must be after from");
                if (end - start > TimeSpan.FromDays(3660))
                    throw new DevelopmentApiException(400, "invalid_range", "custom range exceeds 10 years");
                return new RangeInfo { Kind = "custom", From = start, To = end };
            default:
                throw new DevelopmentApiException(400, "invalid_range", "range must be today, 7d, 30d, all or custom");
        }
    }

    private static string? NormalizeFilter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (v.Length > 256 || v.Any(c => c < 32))
            throw new DevelopmentApiException(400, "invalid_filter", "filter value is too long or has control characters");
        return v;
    }

    private JsonObject RangeJson(RangeInfo r) => new()
    {
        ["kind"] = r.Kind,
        ["from"] = r.From.ToUniversalTime().ToString("O"),
        ["to"] = r.To.ToUniversalTime().ToString("O"),
        ["timezone"] = "UTC",
        ["attribution"] = new JsonObject
        {
            ["attempts"] = "attempt completion date (UTC)",
            ["sessions"] = "session completion date (UTC); fallback session creation date for active sessions"
        }
    };

    private sealed class UsageContext
    {
        public required DevelopmentSettings Settings { get; init; }
        public required RangeInfo Range { get; init; }
        public required string? ProjectFilter { get; init; }
        public required string? ClientFilter { get; init; }
        public required string? TeacherFilter { get; init; }
        public required string? WorkerFilter { get; init; }
        public required string? QualityFilter { get; init; }
        public required string? OutcomeFilter { get; init; }
        public required bool IncludeSynthetic { get; init; }
        public required List<DevelopmentSession> Sessions { get; init; }
        public required Dictionary<Guid, DevelopmentSession> SessionMap { get; init; }
        public required List<DevelopmentTask> Tasks { get; init; }
        public required Dictionary<Guid, List<DevelopmentTask>> TasksBySession { get; init; }
        public required List<DevelopmentUsageRecord> RealRecords { get; init; }
        public required List<DevelopmentUsageRecord> SyntheticRecords { get; init; }
        public required List<DevelopmentToolTelemetry> RealToolTelemetry { get; init; }
        public required List<DevelopmentToolTelemetry> SyntheticToolTelemetry { get; init; }
        public required List<DevelopmentTeacherUsage> RealTeacherRows { get; init; }
        public required List<DevelopmentTeacherUsage> SyntheticTeacherRows { get; init; }
        public required List<DevelopmentTeacherUsage> AllTeacherRows { get; init; }
        public required List<DevelopmentSavingsComparison> Comparisons { get; init; }
        public required Dictionary<Guid, DevelopmentBaseline> Baselines { get; init; }
        public required List<DevelopmentRate> Rates { get; init; }
        public required HashSet<Guid> RangeSessionIds { get; init; }
        public required HashSet<Guid> TeacherMatchedSessionIds { get; init; }
        public required HashSet<Guid> RecordFilterMatchedSessionIds { get; init; }
    }

    private async Task<UsageContext> LoadUsageContextAsync(
        string? projectId, string? range, string? from, string? to,
        string? client, string? teacher, string? worker, string? quality, string? outcome,
        bool includeSynthetic, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var settings = await GetSettingsAsync(ct);
        if (string.IsNullOrWhiteSpace(projectId) && !auth.IsAdmin)
            projectId = auth.ProjectId;
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            projectId = RequireProjectId(projectId);
            if (!auth.CanAccessProject(projectId))
                throw new DevelopmentApiException(403, "project_scope_denied", "credential is not scoped to this project");
        }
        var rangeInfo = ParseRangeQuery(range, from, to, DateTimeOffset.UtcNow);
        var clientFilter = NormalizeFilter(client);
        var teacherFilter = NormalizeFilter(teacher);
        var workerFilter = NormalizeFilter(worker);
        var qualityFilter = NormalizeFilter(quality);
        var outcomeFilter = NormalizeFilter(outcome);

        IQueryable<DevelopmentSession> sQ = _db.DevelopmentSessions.AsNoTracking();
        IQueryable<DevelopmentTask> tQ = _db.DevelopmentTasks.AsNoTracking();
        IQueryable<DevelopmentUsageRecord> uQ = _db.DevelopmentUsageRecords.AsNoTracking();
        IQueryable<DevelopmentToolTelemetry> ttQ = _db.DevelopmentToolTelemetry.AsNoTracking();
        IQueryable<DevelopmentTeacherUsage> tuQ = _db.DevelopmentTeacherUsage.AsNoTracking();
        IQueryable<DevelopmentSavingsComparison> cmpQ = _db.DevelopmentSavingsComparisons.AsNoTracking();
        IQueryable<DevelopmentBaseline> bQ = _db.DevelopmentBaselines.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            sQ = sQ.Where(x => x.ProjectId == projectId);
            tQ = tQ.Where(x => x.ProjectId == projectId);
            uQ = uQ.Where(x => x.ProjectId == projectId);
            ttQ = ttQ.Where(x => x.ProjectId == projectId);
            tuQ = tuQ.Where(x => x.ProjectId == projectId);
            cmpQ = cmpQ.Where(x => x.ProjectId == projectId);
            bQ = bQ.Where(x => x.ProjectId == projectId);
        }
        var sessions = await sQ.ToListAsync(ct);
        var tasks = await tQ.ToListAsync(ct);
        var allRecords = await uQ.ToListAsync(ct);
        var allToolTelemetry = await ttQ.ToListAsync(ct);
        var allTeacher = await tuQ.ToListAsync(ct);
        var allComparisons = await cmpQ.ToListAsync(ct);
        var allBaselines = await bQ.ToListAsync(ct);
        var rates = await _db.DevelopmentRates.AsNoTracking().ToListAsync(ct);
        var sessionMap = sessions.ToDictionary(s => s.Id);
        var tasksBySession = tasks.GroupBy(t => t.SessionId ?? Guid.Empty).ToDictionary(g => g.Key, g => g.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToList());

        bool InRange(DateTimeOffset? ts) => ts.HasValue && ts.Value.ToUniversalTime() >= rangeInfo.From && ts.Value.ToUniversalTime() < rangeInfo.To;
        var rangeSessionIds = sessions
            .Where(s => InRange(s.ClosedAt ?? s.CreatedAt))
            .Where(s => clientFilter is null || string.Equals(s.ClientId, clientFilter, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Id)
            .ToHashSet();
        // Teacher filter narrows sessions to those with a matching teacher record.
        var teacherMatched = new HashSet<Guid>();
        if (teacherFilter is null)
        {
            teacherMatched.UnionWith(rangeSessionIds);
        }
        else
        {
            foreach (var row in allTeacher)
            {
                if (!rangeSessionIds.Contains(row.SessionId)) continue;
                if (string.Equals(row.TeacherClient, teacherFilter, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(row.TeacherModel, teacherFilter, StringComparison.OrdinalIgnoreCase))
                    teacherMatched.Add(row.SessionId);
            }
        }

        var recordFilterMatched = new HashSet<Guid>(rangeSessionIds);
        if (workerFilter is not null)
        {
            recordFilterMatched.IntersectWith(allRecords.Where(r =>
                (r.WorkerPreset?.Equals(workerFilter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (r.TargetAlias?.Equals(workerFilter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (r.Model?.Equals(workerFilter, StringComparison.OrdinalIgnoreCase) ?? false))
                .Where(r => r.SessionId.HasValue).Select(r => r.SessionId!.Value));
        }
        if (qualityFilter is not null)
        {
            recordFilterMatched.IntersectWith(allRecords.Where(r => r.Quality.Equals(qualityFilter, StringComparison.OrdinalIgnoreCase) && r.SessionId.HasValue)
                .Select(r => r.SessionId!.Value));
        }
        if (outcomeFilter is not null)
        {
            recordFilterMatched.IntersectWith(allRecords.Where(r => r.Outcome.Equals(outcomeFilter, StringComparison.OrdinalIgnoreCase) && r.SessionId.HasValue)
                .Select(r => r.SessionId!.Value));
        }

        bool RecordPasses(DevelopmentUsageRecord r)
        {
            var ts = r.CompletedAt ?? r.RecordedAt;
            if (ts.ToUniversalTime() < rangeInfo.From || ts.ToUniversalTime() >= rangeInfo.To) return false;
            if (clientFilter is not null)
            {
                if (r.SessionId is not { } sid || !sessionMap.TryGetValue(sid, out var sess)) return false;
                if (!string.Equals(sess.ClientId, clientFilter, StringComparison.OrdinalIgnoreCase)) return false;
            }
            if (teacherFilter is not null)
            {
                if (r.SessionId is not { } sid || !teacherMatched.Contains(sid)) return false;
            }
            if (workerFilter is not null)
            {
                var ok = (r.WorkerPreset?.Equals(workerFilter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                         (r.TargetAlias?.Equals(workerFilter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                         (r.Model?.Equals(workerFilter, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!ok) return false;
            }
            if (qualityFilter is not null && !r.Quality.Equals(qualityFilter, StringComparison.OrdinalIgnoreCase)) return false;
            if (outcomeFilter is not null && !r.Outcome.Equals(outcomeFilter, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        var recordsInScope = allRecords.Where(RecordPasses).ToList();
        var teacherRowsInScope = allTeacher
            .Where(r => rangeSessionIds.Contains(r.SessionId))
            .Where(r => teacherFilter is null ||
                string.Equals(r.TeacherClient, teacherFilter, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.TeacherModel, teacherFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (workerFilter is not null || qualityFilter is not null || outcomeFilter is not null)
        {
            var allowedSessions = recordFilterMatched;
            teacherRowsInScope = teacherRowsInScope.Where(r => allowedSessions.Contains(r.SessionId)).ToList();
        }

        var comparisonsScope = allComparisons
            .Where(c => rangeSessionIds.Contains(c.SessionId))
            .Where(c =>
            {
                if (teacherFilter is null && workerFilter is null && qualityFilter is null && outcomeFilter is null) return true;
                return teacherMatched.Contains(c.SessionId) && recordFilterMatched.Contains(c.SessionId);
            })
            .ToList();

        var toolRowsInScope = allToolTelemetry
            .Where(r => r.RecordedAt.ToUniversalTime() >= rangeInfo.From && r.RecordedAt.ToUniversalTime() < rangeInfo.To)
            .Where(r => clientFilter is null || (r.SessionId is { } tsid && sessionMap.TryGetValue(tsid, out var tsess) && string.Equals(tsess.ClientId, clientFilter, StringComparison.OrdinalIgnoreCase)))
            .Where(r => teacherFilter is null || (r.SessionId is { } tsid2 && teacherMatched.Contains(tsid2)))
            .ToList();
        return new UsageContext
        {
            Settings = settings,
            Range = rangeInfo,
            ProjectFilter = string.IsNullOrWhiteSpace(projectId) ? null : projectId,
            ClientFilter = clientFilter,
            TeacherFilter = teacherFilter,
            WorkerFilter = workerFilter,
            QualityFilter = qualityFilter,
            OutcomeFilter = outcomeFilter,
            IncludeSynthetic = includeSynthetic,
            Sessions = sessions,
            SessionMap = sessionMap,
            Tasks = tasks,
            TasksBySession = tasksBySession,
            RealRecords = recordsInScope.Where(r => !r.Synthetic).ToList(),
            SyntheticRecords = recordsInScope.Where(r => r.Synthetic).ToList(),
            RealToolTelemetry = toolRowsInScope.Where(r => !r.Synthetic).ToList(),
            SyntheticToolTelemetry = toolRowsInScope.Where(r => r.Synthetic).ToList(),
            RealTeacherRows = teacherRowsInScope.Where(r => !r.Synthetic).ToList(),
            SyntheticTeacherRows = teacherRowsInScope.Where(r => r.Synthetic).ToList(),
            AllTeacherRows = teacherRowsInScope,
            Comparisons = comparisonsScope,
            Baselines = allBaselines.ToDictionary(b => b.Id),
            Rates = rates,
            RangeSessionIds = rangeSessionIds,
            TeacherMatchedSessionIds = teacherMatched,
            RecordFilterMatchedSessionIds = recordFilterMatched
        };
    }

    private JsonObject FilterJson(UsageContext ctx) => new()
    {
        ["projectId"] = ctx.ProjectFilter,
        ["client"] = ctx.ClientFilter,
        ["teacher"] = ctx.TeacherFilter,
        ["worker"] = ctx.WorkerFilter,
        ["quality"] = ctx.QualityFilter,
        ["outcome"] = ctx.OutcomeFilter,
        ["includeSynthetic"] = ctx.IncludeSynthetic
    };

    // ==================== TEACHER TOOL TELEMETRY ====================

    private static int ReadNonNegInt(JsonObject body, string key, int fallback, int max = 1_000_000)
    {
        if (!body.TryGetPropertyValue(key, out var node) || node is null) return fallback;
        if (node is not JsonValue v) throw new DevelopmentApiException(400, "invalid_value", $"{key} must be an integer");
        int n;
        if (!v.TryGetValue<int>(out n))
        {
            if (v.TryGetValue<long>(out var l) && l >= 0 && l <= max) n = (int)l;
            else throw new DevelopmentApiException(400, "invalid_value", $"{key} must be a non-negative integer");
        }
        if (n < 0 || n > max) throw new DevelopmentApiException(400, "invalid_value", $"{key} must be between 0 and {max}");
        return n;
    }

    private static long ReadNonNegLong(JsonObject body, string key, long fallback)
    {
        if (!body.TryGetPropertyValue(key, out var node) || node is null) return fallback;
        if (node is not JsonValue v) throw new DevelopmentApiException(400, "invalid_value", $"{key} must be an integer");
        long n;
        if (v.TryGetValue<long>(out var l)) n = l;
        else if (v.TryGetValue<int>(out var i)) n = i;
        else throw new DevelopmentApiException(400, "invalid_value", $"{key} must be a non-negative integer");
        if (n < 0 || n > 1_000_000_000_000_000L) throw new DevelopmentApiException(400, "invalid_value", $"{key} is out of range");
        return n;
    }

    private JsonObject ToolTelemetryToJson(DevelopmentToolTelemetry t) => new()
    {
        ["id"] = t.Id,
        ["projectId"] = t.ProjectId,
        ["sessionId"] = t.SessionId,
        ["taskId"] = t.TaskId,
        ["toolName"] = t.ToolName,
        ["calls"] = t.Calls,
        ["requestBytes"] = t.RequestBytes,
        ["responseBytes"] = t.ResponseBytes,
        ["waitMs"] = t.WaitMs,
        ["durationMs"] = t.DurationMs,
        ["errorCalls"] = t.ErrorCalls,
        ["retries"] = t.Retries,
        ["failureCategory"] = t.FailureCategory,
        ["synthetic"] = t.Synthetic,
        ["firstAt"] = t.FirstAt.ToUniversalTime().ToString("O"),
        ["lastAt"] = t.LastAt.ToUniversalTime().ToString("O"),
        ["recordedAt"] = t.RecordedAt.ToUniversalTime().ToString("O")
    };

    public async Task<JsonObject> RecordToolTelemetryAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var projectId = RequireProjectId(body["projectId"]?.GetValue<string>());
        if (!auth.CanAccessProject(projectId))
            throw new DevelopmentApiException(403, "project_scope_denied", "credential is not scoped to this project");
        var settings = await GetSettingsAsync(ct);
        if (!settings.UsageHistoryEnabled)
            return new JsonObject { ["enabled"] = false, ["created"] = false, ["message"] = "Usage history collection is opted out; telemetry was not stored." };
        var toolName = (body["toolName"]?.GetValue<string>() ?? "").Trim();
        if (toolName.Length == 0 || toolName.Length > 64 || !SafeTokenRx.IsMatch(toolName))
            throw new DevelopmentApiException(400, "invalid_tool_name", "toolName must be a bounded safe identifier");
        Guid? sessionId = null;
        if (body["sessionId"] is JsonValue sv && !string.IsNullOrWhiteSpace(sv.GetValue<string>()))
            sessionId = Guid.TryParse(sv.GetValue<string>(), out var sid) ? sid : throw new DevelopmentApiException(400, "invalid_session_id", "sessionId must be a UUID");
        Guid? taskId = null;
        if (body["taskId"] is JsonValue tv && !string.IsNullOrWhiteSpace(tv.GetValue<string>()))
            taskId = Guid.TryParse(tv.GetValue<string>(), out var tid) ? tid : throw new DevelopmentApiException(400, "invalid_task_id", "taskId must be a UUID");
        if (sessionId is { } sidCheck)
        {
            var session = await _db.DevelopmentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sidCheck, ct)
                ?? throw new DevelopmentApiException(404, "session_not_found", "session not found");
            if (session.ProjectId != projectId)
                throw new DevelopmentApiException(403, "session_project_mismatch", "session does not belong to this project");
        }
        if (taskId is { } tidCheck)
        {
            var task = await _db.DevelopmentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tidCheck, ct)
                ?? throw new DevelopmentApiException(404, "task_not_found", "task not found");
            if (task.ProjectId != projectId)
                throw new DevelopmentApiException(403, "task_project_mismatch", "task does not belong to this project");
            if (sessionId is { } sidCheck2 && task.SessionId.HasValue && task.SessionId.Value != sidCheck2)
                throw new DevelopmentApiException(403, "task_session_mismatch", "task does not belong to the supplied session");
        }
        int calls = Math.Max(1, ReadNonNegInt(body, "calls", 1, 100000));
        long requestBytes = ReadNonNegLong(body, "requestBytes", 0);
        long responseBytes = ReadNonNegLong(body, "responseBytes", 0);
        long waitMs = ReadNonNegLong(body, "waitMs", 0);
        long durationMs = ReadNonNegLong(body, "durationMs", 0);
        int errorCalls = ReadNonNegInt(body, "errorCalls", 0, 100000);
        int retries = ReadNonNegInt(body, "retries", 0, 100000);
        string? failureCategory = body["failureCategory"]?.GetValue<string?>();
        if (!string.IsNullOrWhiteSpace(failureCategory))
        {
            failureCategory = failureCategory.Trim().ToLowerInvariant();
            if (!System.Text.RegularExpressions.Regex.IsMatch(failureCategory, @"^[a-z][a-z0-9_]{0,63}$"))
                throw new DevelopmentApiException(400, "invalid_failure_category", "failureCategory must be a safe lowercase token");
        }
        else failureCategory = null;
        bool synthetic = body["synthetic"] is JsonValue synV && synV.TryGetValue<bool>(out var synB) && synB;
        var at = ParseOptionalUtc(body, "at") ?? DateTimeOffset.UtcNow;
        var callerDedupKey = body["dedupKey"]?.GetValue<string>();
        string dedupInput;
        if (string.IsNullOrWhiteSpace(callerDedupKey))
        {
            var raw = $"{settings.RouterId}|{projectId}|{sessionId:N}|{taskId:N}|{toolName}|{at:O}|{calls}|{requestBytes}|{responseBytes}|{waitMs}|{durationMs}|{errorCalls}|{retries}|{failureCategory}|{synthetic}";
            dedupInput = "auto:" + raw;
        }
        else
        {
            callerDedupKey = callerDedupKey.Trim();
            if (callerDedupKey.Length > 512) throw new DevelopmentApiException(400, "invalid_dedup_key", "dedupKey is too long");
            dedupInput = "caller:" + callerDedupKey;
        }
        // Deduplication is namespaced by router + project: caller-supplied keys can only dedupe
        // records within their own project and can never read or collide with another project's row.
        var scopedRaw = $"{settings.RouterId}\n{projectId}\n{dedupInput}";
        var dedupKey = "tt1p:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scopedRaw))).ToLowerInvariant();
        await TaskGate.WaitAsync(ct);
        try
        {
            var existing = await _db.DevelopmentToolTelemetry.FirstOrDefaultAsync(t => t.DedupKey == dedupKey && t.ProjectId == projectId, ct);
            if (existing is not null)
                return new JsonObject { ["created"] = false, ["telemetry"] = ToolTelemetryToJson(existing) };
            var row = new DevelopmentToolTelemetry
            {
                RouterId = settings.RouterId,
                DedupKey = dedupKey,
                ProjectId = projectId,
                SessionId = sessionId,
                TaskId = taskId,
                ToolName = toolName,
                Calls = calls,
                RequestBytes = requestBytes,
                ResponseBytes = responseBytes,
                WaitMs = waitMs,
                DurationMs = durationMs,
                ErrorCalls = errorCalls,
                Retries = retries,
                FailureCategory = failureCategory,
                Synthetic = synthetic,
                FirstAt = at,
                LastAt = at,
                RecordedAt = DateTimeOffset.UtcNow
            };
            _db.DevelopmentToolTelemetry.Add(row);
            await _db.SaveChangesAsync(ct);
            return new JsonObject { ["created"] = true, ["telemetry"] = ToolTelemetryToJson(row) };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> ListToolTelemetryAsync(string? projectId, Guid? sessionId, int limit, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(projectId) && !auth.IsAdmin)
            projectId = auth.ProjectId;
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            projectId = RequireProjectId(projectId);
            if (!auth.CanAccessProject(projectId))
                throw new DevelopmentApiException(403, "project_scope_denied", "credential is not scoped to this project");
        }
        limit = Math.Clamp(limit, 1, 500);
        var q = _db.DevelopmentToolTelemetry.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(projectId)) q = q.Where(t => t.ProjectId == projectId);
        if (sessionId is { } sid) q = q.Where(t => t.SessionId == sid);
        var loadedRows = await q.ToListAsync(ct);
        var rows = loadedRows.OrderByDescending(t => t.RecordedAt).Take(limit).ToList();
        var arr = new JsonArray();
        foreach (var r in rows) arr.Add(ToolTelemetryToJson(r));
        return new JsonObject { ["telemetry"] = arr, ["count"] = arr.Count };
    }

    // ==================== RECORD ATTEMPT / BACKFILL / CLEANUP ====================

    public async Task<JsonObject> BackfillUsageAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "usage backfill requires local administration");
        var settings = await GetSettingsAsync(ct);
        bool dryRun = body["dryRun"] is JsonValue dv && dv.TryGetValue<bool>(out var dr) && dr;
        string? projectFilter = null;
        if (body["projectId"] is JsonValue pv && pv.TryGetValue<string>(out var pRaw) && !string.IsNullOrWhiteSpace(pRaw))
            projectFilter = RequireProjectId(pRaw);
        if (!settings.UsageHistoryEnabled)
        {
            return new JsonObject
            {
                ["enabled"] = false,
                ["created"] = 0,
                ["skipped"] = 0,
                ["existing"] = 0,
                ["message"] = "Usage history collection is disabled (opt-out); no records were created."
            };
        }
        var routerId = settings.RouterId;
        var now = DateTimeOffset.UtcNow;
        await TaskGate.WaitAsync(ct);
        try
        {
            var tasksQ = _db.DevelopmentTasks.AsNoTracking().AsQueryable();
            if (projectFilter is not null) tasksQ = tasksQ.Where(t => t.ProjectId == projectFilter);
            var tasks = await tasksQ.ToListAsync(ct);
            var taskIds = tasks.Select(t => t.Id).ToHashSet();
            var allAttempts = await _db.DevelopmentTaskAttempts.AsNoTracking().ToListAsync(ct);
            var attempts = projectFilter is null ? allAttempts : allAttempts.Where(a => taskIds.Contains(a.TaskId)).ToList();
            var attemptsByTask = attempts.GroupBy(a => a.TaskId).ToDictionary(g => g.Key, g => g.OrderBy(a => a.AttemptNumber).ToList());
            var existingKeys = (await _db.DevelopmentUsageRecords.AsNoTracking().Select(r => r.DedupKey).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

            int created = 0, existing = 0, skipped = 0, legacyCount = 0;
            int measured = 0, partial = 0, missing = 0, malformed = 0, unavailable = 0;
            var newRecords = new List<DevelopmentUsageRecord>();
            var attemptLinks = new Dictionary<Guid, Guid>();
            var taskById = tasks.ToDictionary(t => t.Id);

            void AddRecord(DevelopmentUsageRecord rec, DevelopmentTaskAttempt? attempt)
            {
                if (!existingKeys.Add(rec.DedupKey))
                {
                    existing++;
                    return;
                }
                created++;
                if (rec.LegacyPartial) legacyCount++;
                switch (rec.UsageStatus)
                {
                    case "measured": measured++; break;
                    case "partial": partial++; break;
                    case "malformed": malformed++; break;
                    case "unavailable": unavailable++; break;
                    default: missing++; break;
                }
                newRecords.Add(rec);
                if (attempt is not null) attemptLinks[attempt.Id] = rec.Id;
            }

            foreach (var task in tasks)
            {
                var tAttempts = attemptsByTask.TryGetValue(task.Id, out var list) ? list : [];
                if (tAttempts.Count == 0)
                {
                    if (!string.IsNullOrWhiteSpace(task.UsageJson))
                    {
                        var (node, failed) = ParseStoredUsage(task.UsageJson);
                        var legacy = BuildLegacyUsageRecord(routerId, task, node, failed, now);
                        AddRecord(legacy, null);
                    }
                    continue;
                }
                bool anyAttemptUsage = tAttempts.Any(a => !string.IsNullOrWhiteSpace(a.UsageJson));
                foreach (var attempt in tAttempts)
                {
                    if (attempt.UsageHistorySuppressed) continue;
                    var dedup = UsageDedupKey(routerId, task.ProjectId, task.SessionId, task.Id, attempt.AttemptNumber);
                    if (existingKeys.Contains(dedup))
                    {
                        existing++;
                        continue;
                    }
                    var (node, failed) = ParseStoredUsage(attempt.UsageJson);
                    var rec = BuildUsageRecord(routerId, task, attempt, node, failed, now, "backfill_attempt", dedup);
                    AddRecord(rec, attempt);
                }
                if (!anyAttemptUsage && !tAttempts.Any(a => a.UsageHistorySuppressed) && !string.IsNullOrWhiteSpace(task.UsageJson))
                {
                    var (node, failed) = ParseStoredUsage(task.UsageJson);
                    var legacy = BuildLegacyUsageRecord(routerId, task, node, failed, now);
                    AddRecord(legacy, null);
                }
            }

            if (!dryRun && newRecords.Count > 0)
            {
                _db.DevelopmentUsageRecords.AddRange(newRecords);
                var attemptIds = attemptLinks.Keys.ToList();
                var trackedAttempts = await _db.DevelopmentTaskAttempts.Where(a => attemptIds.Contains(a.Id)).ToListAsync(ct);
                foreach (var a in trackedAttempts)
                {
                    if (attemptLinks.TryGetValue(a.Id, out var recId) && a.UsageRecordId is null)
                        a.UsageRecordId = recId;
                }
                await _db.SaveChangesAsync(ct);
            }
            return new JsonObject
            {
                ["enabled"] = true,
                ["dryRun"] = dryRun,
                ["created"] = created,
                ["existing"] = existing,
                ["skipped"] = skipped,
                ["legacyPartial"] = legacyCount,
                ["measured"] = measured,
                ["partial"] = partial,
                ["missing"] = missing,
                ["malformed"] = malformed,
                ["unavailable"] = unavailable,
                ["projectId"] = projectFilter
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    private static DateTimeOffset? ParseOptionalUtc(JsonObject body, string key)
    {
        if (!body.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s))
            throw new DevelopmentApiException(400, "invalid_timestamp", $"{key} must be an ISO-8601 timestamp");
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            throw new DevelopmentApiException(400, "invalid_timestamp", $"{key} must be an ISO-8601 timestamp");
        return dt.ToUniversalTime();
    }

    // Keep operational attempts, but never reconstruct removed history on replay/backfill.
    private async Task SuppressUsageSourcesAsync(IEnumerable<DevelopmentUsageRecord> rows, CancellationToken ct,
        string? projectId = null)
    {
        var taskIds = rows.Select(r => r.TaskId).ToHashSet();
        var attemptIds = rows.Where(r => r.AttemptId.HasValue).Select(r => r.AttemptId!.Value).ToHashSet();
        var tasks = await _db.DevelopmentTasks
            .Where(t => taskIds.Contains(t.Id) || (projectId != null && t.ProjectId == projectId))
            .ToListAsync(ct);
        foreach (var task in tasks) task.UsageJson = null;
        var projectTasks = tasks.Select(t => t.Id).ToHashSet();
        var attempts = await _db.DevelopmentTaskAttempts
            .Where(a => attemptIds.Contains(a.Id) || (projectId != null && projectTasks.Contains(a.TaskId)))
            .ToListAsync(ct);
        foreach (var attempt in attempts)
        {
            attempt.UsageRecordId = null;
            attempt.UsageHistorySuppressed = true;
            attempt.UsageJson = null;
        }
    }

    public async Task<JsonObject> CleanupUsageAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "usage cleanup requires local administration");
        var settings = await GetSettingsAsync(ct);
        int days = settings.UsageHistoryRetentionDays;
        if (body["days"] is not null)
        {
            if (body["days"] is not JsonValue dv || !dv.TryGetValue<int>(out days) || days < 0 || days > 3650)
                throw new DevelopmentApiException(400, "invalid_retention", "days must be 0..3650 (0 keeps until manual deletion)");
        }
        bool dryRun = body["dryRun"] is JsonValue drv && drv.TryGetValue<bool>(out var dr) && dr;
        var now = ParseOptionalUtc(body, "now") ?? DateTimeOffset.UtcNow;
        await TaskGate.WaitAsync(ct);
        try
        {
            if (days == 0)
            {
                return new JsonObject
                {
                    ["dryRun"] = dryRun,
                    ["retentionDays"] = 0,
                    ["deletedUsageRecords"] = 0,
                    ["deletedTeacherUsage"] = 0,
                    ["deletedComparisons"] = 0,
                    ["message"] = "Retention is disabled (0 = keep until manual deletion)."
                };
            }
            var cutoff = now.AddDays(-days);
            var allUsage = await _db.DevelopmentUsageRecords.ToListAsync(ct);
            var usage = allUsage.Where(r => (r.CompletedAt ?? r.RecordedAt) < cutoff).ToList();
            var teacher = (await _db.DevelopmentTeacherUsage.ToListAsync(ct))
                .Where(r => r.WindowEnd < cutoff || r.RecordedAt < cutoff).ToList();
            var comparisons = (await _db.DevelopmentSavingsComparisons.ToListAsync(ct))
                .Where(c => c.CreatedAt < cutoff).ToList();
            var toolTelemetry = (await _db.DevelopmentToolTelemetry.ToListAsync(ct))
                .Where(t => t.RecordedAt < cutoff).ToList();
            int syntheticUsage = usage.Count(r => r.Synthetic);
            if (!dryRun)
            {
                await SuppressUsageSourcesAsync(usage, ct);
                _db.DevelopmentUsageRecords.RemoveRange(usage);
                _db.DevelopmentTeacherUsage.RemoveRange(teacher);
                _db.DevelopmentSavingsComparisons.RemoveRange(comparisons);
                _db.DevelopmentToolTelemetry.RemoveRange(toolTelemetry);
                await _db.SaveChangesAsync(ct);
            }
            return new JsonObject
            {
                ["dryRun"] = dryRun,
                ["retentionDays"] = days,
                ["cutoff"] = cutoff.ToUniversalTime().ToString("O"),
                ["now"] = now.ToUniversalTime().ToString("O"),
                ["deletedUsageRecords"] = usage.Count,
                ["deletedSyntheticUsageRecords"] = syntheticUsage,
                ["deletedTeacherUsage"] = teacher.Count,
                ["deletedComparisons"] = comparisons.Count,
                ["deletedToolTelemetry"] = toolTelemetry.Count,
                ["artifactGcIndependent"] = true
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> DeleteUsageRecordAsync(Guid id, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "usage deletion requires local administration");
        await TaskGate.WaitAsync(ct);
        try
        {
            var row = await _db.DevelopmentUsageRecords.FirstOrDefaultAsync(r => r.Id == id, ct)
                ?? throw new DevelopmentApiException(404, "usage_record_not_found", "usage record not found");
            await SuppressUsageSourcesAsync([row], ct);
            _db.DevelopmentUsageRecords.Remove(row);
            await _db.SaveChangesAsync(ct);
            return new JsonObject { ["deleted"] = true, ["id"] = id };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> DeleteProjectUsageAsync(string projectId, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "project usage deletion requires local administration");
        projectId = RequireProjectId(projectId);
        await TaskGate.WaitAsync(ct);
        try
        {
            var baselines = await _db.DevelopmentBaselines.Where(b => b.ProjectId == projectId).ToListAsync(ct);
            var baselineIds = baselines.Select(b => b.Id).ToList();
            var runs = await _db.DevelopmentBaselineRuns.Where(r => baselineIds.Contains(r.BaselineId)).ToListAsync(ct);
            var usage = await _db.DevelopmentUsageRecords.Where(r => r.ProjectId == projectId).ToListAsync(ct);
            var teacher = await _db.DevelopmentTeacherUsage.Where(r => r.ProjectId == projectId).ToListAsync(ct);
            var comparisons = await _db.DevelopmentSavingsComparisons.Where(c => c.ProjectId == projectId).ToListAsync(ct);
            var toolTelemetry = await _db.DevelopmentToolTelemetry.Where(t => t.ProjectId == projectId).ToListAsync(ct);
            _db.DevelopmentUsageRecords.RemoveRange(usage);
            _db.DevelopmentTeacherUsage.RemoveRange(teacher);
            _db.DevelopmentSavingsComparisons.RemoveRange(comparisons);
            _db.DevelopmentToolTelemetry.RemoveRange(toolTelemetry);
            _db.DevelopmentBaselineRuns.RemoveRange(runs);
            _db.DevelopmentBaselines.RemoveRange(baselines);
            await SuppressUsageSourcesAsync(usage, ct, projectId);
            await _db.SaveChangesAsync(ct);
            return new JsonObject
            {
                ["deleted"] = true,
                ["projectId"] = projectId,
                ["deletedUsageRecords"] = usage.Count,
                ["deletedTeacherUsage"] = teacher.Count,
                ["deletedComparisons"] = comparisons.Count,
                ["deletedBaselines"] = baselines.Count,
                ["deletedBaselineRuns"] = runs.Count,
                ["deletedToolTelemetry"] = toolTelemetry.Count
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    // ==================== TEACHER USAGE ====================

    private static JsonObject TeacherUsageToJson(DevelopmentTeacherUsage r) => new()
    {
        ["id"] = r.Id,
        ["projectId"] = r.ProjectId,
        ["sessionId"] = r.SessionId,
        ["taskId"] = r.TaskId,
        ["teacherClient"] = r.TeacherClient,
        ["teacherModel"] = r.TeacherModel,
        ["provider"] = r.Provider,
        ["measurementSource"] = r.MeasurementSource,
        ["measurementKind"] = r.MeasurementKind,
        ["seriesId"] = r.SeriesId,
        ["sequence"] = r.Sequence,
        ["importId"] = r.ImportId,
        ["windowStart"] = r.WindowStart.ToUniversalTime().ToString("O"),
        ["windowEnd"] = r.WindowEnd.ToUniversalTime().ToString("O"),
        ["completeness"] = r.Completeness,
        ["completenessReason"] = r.CompletenessReason,
        ["userReported"] = r.UserReported,
        ["synthetic"] = r.Synthetic,
        ["attribution"] = r.Attribution,
        ["usageMappingVersion"] = r.UsageMappingVersion,
        ["input"] = r.RawInput,
        ["output"] = r.RawOutput,
        ["reasoning"] = r.RawReasoning,
        ["cacheRead"] = r.RawCacheRead,
        ["cacheWrite"] = r.RawCacheWrite,
        ["total"] = r.TotalTokens,
        ["correctsId"] = r.CorrectsId,
        ["supersededById"] = r.SupersededById,
        ["effective"] = r.SupersededById is null,
        ["recordedAt"] = r.RecordedAt.ToUniversalTime().ToString("O")
    };

    private static long MappingTotal(long input, long output) => input + output;

    private sealed class TeacherInput
    {
        public required string ProjectId;
        public required Guid SessionId;
        public Guid? TaskId;
        public required string TeacherClient;
        public required string TeacherModel;
        public string? Provider;
        public required string MeasurementSource;
        public required string MeasurementKind;
        public required string SeriesId;
        public required long Sequence;
        public string? ImportId;
        public required DateTimeOffset WindowStart;
        public required DateTimeOffset WindowEnd;
        public required string Completeness;
        public string? CompletenessReason;
        public required string Attribution;
        public required long Input;
        public required long Output;
        public long Reasoning;
        public long CacheRead;
        public long CacheWrite;
        public required bool Synthetic;
        public required string RequestKey;
    }

    private static void RejectConversationKeys(JsonObject obj, string where)
    {
        foreach (var kv in obj)
        {
            if (ConversationKeys.Contains(kv.Key))
                throw new DevelopmentApiException(400, "conversation_text_not_allowed", $"{where} contains disallowed conversation/content field '{kv.Key}'; only counters and metadata are accepted");
        }
    }

    private static string ParseSafeLabel(string? raw, string field, int maxLen, string code = "invalid_teacher_usage", bool required = true)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0)
        {
            if (required) throw new DevelopmentApiException(400, code, $"{field} is required");
            return "";
        }
        if (s.Length > maxLen || s.Any(c => c < 32) || s.Contains("://") || s.Contains('\\') || s.StartsWith('/'))
            throw new DevelopmentApiException(400, code, $"{field} must be a bounded safe identifier");
        if (!SimpleLabelRx.IsMatch(s))
            throw new DevelopmentApiException(400, code, $"{field} contains unsupported characters");
        return s;
    }

    private static (long Input, long Output, long Reasoning, long CacheRead, long CacheWrite) ParseTeacherCounters(
        JsonObject body, string code = "invalid_teacher_usage",
        (long? I, long? O, long? R, long? CR, long? CW)? fallback = null)
    {
        long? Get(string key, long? fb)
        {
            if (!body.TryGetPropertyValue(key, out var node) || node is null)
                return fb;
            if (node is not JsonValue jv || !jv.TryGetValue<long>(out var n) || n < 0)
            {
                if (node is JsonValue dv && dv.TryGetValue<double>(out var d) && !double.IsNaN(d) && !double.IsInfinity(d) && d >= 0 && Math.Truncate(d) == d)
                    return (long)d;
                throw new DevelopmentApiException(400, code, $"{key} must be a non-negative integer");
            }
            return n;
        }
        var input = Get("input", fallback?.I);
        var output = Get("output", fallback?.O);
        if (input is null || output is null)
            throw new DevelopmentApiException(400, code, "input and output counters are required (mapping v1)");
        var reasoning = Get("reasoning", fallback?.R) ?? 0;
        var cacheRead = Get("cacheRead", fallback?.CR) ?? 0;
        var cacheWrite = Get("cacheWrite", fallback?.CW) ?? 0;
        var computed = input.Value + output.Value;
        if (body.TryGetPropertyValue("total", out var totalNode) && totalNode is not null)
        {
            if (totalNode is not JsonValue tv || !tv.TryGetValue<long>(out var total) || total < 0 || total != computed)
                throw new DevelopmentApiException(400, "usage_mapping_mismatch", $"total must equal input + output ({computed}) for mapping v{UsageMappingVersion}");
        }
        return (input.Value, output.Value, reasoning, cacheRead, cacheWrite);
    }

    private async Task<TeacherInput> ValidateTeacherInputAsync(
        JsonObject obj, DevelopmentPrincipal auth, string source, string? importId, string requestKey,
        DevelopmentTeacherUsage? correcting = null, CancellationToken ct = default)
    {
        if (correcting is not null)
        {
            var cCounters = ParseTeacherCounters(obj, fallback: (correcting.RawInput, correcting.RawOutput, correcting.RawReasoning, correcting.RawCacheRead, correcting.RawCacheWrite));
            var cWinStart = ParseOptionalUtc(obj, "windowStart") ?? correcting.WindowStart;
            var cWinEnd = ParseOptionalUtc(obj, "windowEnd") ?? correcting.WindowEnd;
            if (cWinEnd <= cWinStart)
                throw new DevelopmentApiException(400, "invalid_window", "windowEnd must be after windowStart");
            var cCompleteness = (obj["completeness"]?.GetValue<string>() ?? correcting.Completeness).Trim().ToLowerInvariant();
            if (!TeacherCompleteness.Contains(cCompleteness))
                throw new DevelopmentApiException(400, "invalid_completeness", "completeness must be complete, partial, mixed, reset or incomplete");
            var cReason = obj.ContainsKey("completenessReason")
                ? DevelopmentRedactor.Redact(obj["completenessReason"]?.GetValue<string>(), 256)
                : correcting.CompletenessReason;
            bool cSynthetic = obj["synthetic"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) ? sb : correcting.Synthetic;
            return new TeacherInput
            {
                ProjectId = correcting.ProjectId,
                SessionId = correcting.SessionId,
                TaskId = correcting.TaskId,
                TeacherClient = correcting.TeacherClient,
                TeacherModel = correcting.TeacherModel,
                Provider = correcting.Provider,
                MeasurementSource = correcting.MeasurementSource,
                MeasurementKind = correcting.MeasurementKind,
                SeriesId = correcting.SeriesId,
                Sequence = correcting.Sequence,
                ImportId = correcting.ImportId,
                WindowStart = cWinStart,
                WindowEnd = cWinEnd,
                Completeness = cCompleteness,
                CompletenessReason = string.IsNullOrWhiteSpace(cReason) ? null : cReason,
                Attribution = correcting.Attribution,
                Input = cCounters.Input,
                Output = cCounters.Output,
                Reasoning = cCounters.Reasoning,
                CacheRead = cCounters.CacheRead,
                CacheWrite = cCounters.CacheWrite,
                Synthetic = cSynthetic,
                RequestKey = requestKey
            };
        }
        RejectConversationKeys(obj, "teacher usage entry");
        var projectId = RequireProjectId(obj["projectId"]?.GetValue<string>());
        if (!auth.CanAccessProject(projectId))
            throw new DevelopmentApiException(403, "project_scope_denied", "credential is not scoped to this project");
        if (obj["sessionId"] is not JsonValue sidV || !sidV.TryGetValue<string>(out var sidStr) || !Guid.TryParse(sidStr, out var sessionId))
            throw new DevelopmentApiException(400, "session_required", "sessionId must be a UUID");
        var session = await _db.DevelopmentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (session.ProjectId != projectId)
            throw new DevelopmentApiException(403, "session_project_mismatch", "session does not belong to this project");
        Guid? taskId = null;
        if (obj.TryGetPropertyValue("taskId", out var taskNode) && taskNode is not null)
        {
            if (taskNode is not JsonValue tv || !tv.TryGetValue<string>(out var tStr) || !Guid.TryParse(tStr, out var tid))
                throw new DevelopmentApiException(400, "invalid_task_id", "taskId must be a UUID or null");
            var task = await _db.DevelopmentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid, ct)
                ?? throw new DevelopmentApiException(404, "task_not_found", "task not found");
            if (task.ProjectId != projectId || task.SessionId != sessionId)
                throw new DevelopmentApiException(403, "task_session_mismatch", "task does not belong to this project/session");
            taskId = tid;
        }
        var teacherClient = ParseSafeLabel(obj["teacherClient"]?.GetValue<string>(), "teacherClient", 64, "invalid_teacher");
        var teacherModel = ParseSafeLabel(obj["teacherModel"]?.GetValue<string>(), "teacherModel", 256, "invalid_teacher");
        var provider = obj.TryGetPropertyValue("provider", out var provNode) && provNode is not null
            ? ParseSafeLabel(provNode.GetValue<string>(), "provider", 64, "invalid_teacher", required: false)
            : null;
        if (string.IsNullOrWhiteSpace(provider)) provider = null;
        var kind = (obj["measurementKind"]?.GetValue<string>() ?? "manual_total").Trim().ToLowerInvariant();
        if (kind is not ("manual_total" or "cumulative_snapshot"))
            throw new DevelopmentApiException(400, "invalid_measurement_kind", "measurementKind must be manual_total or cumulative_snapshot");
        string seriesId;
        long sequence;
        if (kind == "cumulative_snapshot")
        {
            seriesId = (obj["seriesId"]?.GetValue<string>() ?? "").Trim();
            if (seriesId.Length == 0 || seriesId.Length > 128 || !SafeTokenRx.IsMatch(seriesId))
                throw new DevelopmentApiException(400, "series_id_required", "cumulative_snapshot requires a safe seriesId");
            if (obj["sequence"] is not JsonValue seqV || !seqV.TryGetValue<long>(out sequence) || sequence < 1)
                throw new DevelopmentApiException(400, "sequence_required", "cumulative_snapshot requires sequence >= 1");
        }
        else
        {
            seriesId = (obj["seriesId"]?.GetValue<string>() ?? "manual").Trim();
            if (seriesId.Length == 0 || seriesId.Length > 128 || !SafeTokenRx.IsMatch(seriesId))
                throw new DevelopmentApiException(400, "invalid_series_id", "seriesId must be a safe identifier");
            sequence = obj["sequence"] is JsonValue seqV && seqV.TryGetValue<long>(out var seq) ? seq : 0;
            if (sequence < 0) throw new DevelopmentApiException(400, "invalid_sequence", "sequence must be >= 0");
        }
        var winStart = ParseOptionalUtc(obj, "windowStart")
            ?? throw new DevelopmentApiException(400, "window_required", "windowStart is required");
        var winEnd = ParseOptionalUtc(obj, "windowEnd")
            ?? throw new DevelopmentApiException(400, "window_required", "windowEnd is required");
        if (winEnd <= winStart)
            throw new DevelopmentApiException(400, "invalid_window", "windowEnd must be after windowStart");
        var completeness = (obj["completeness"]?.GetValue<string>() ?? "complete").Trim().ToLowerInvariant();
        if (!TeacherCompleteness.Contains(completeness))
            throw new DevelopmentApiException(400, "invalid_completeness", "completeness must be complete, partial, mixed, reset or incomplete");
        var reason = DevelopmentRedactor.Redact(obj["completenessReason"]?.GetValue<string>(), 256);
        var attribution = (obj["attribution"]?.GetValue<string>() ?? (taskId is not null ? "task" : "session")).Trim().ToLowerInvariant();
        if (attribution is not ("session" or "task"))
            throw new DevelopmentApiException(400, "invalid_attribution", "attribution must be session or task");
        if (attribution == "task" && taskId is null)
            throw new DevelopmentApiException(400, "task_required", "task attribution requires taskId");
        var counters = ParseTeacherCounters(obj);
        bool synthetic = obj["synthetic"] is JsonValue synV && synV.TryGetValue<bool>(out var synB) && synB;
        return new TeacherInput
        {
            ProjectId = projectId,
            SessionId = sessionId,
            TaskId = taskId,
            TeacherClient = teacherClient,
            TeacherModel = teacherModel,
            Provider = provider,
            MeasurementSource = source,
            MeasurementKind = kind,
            SeriesId = seriesId,
            Sequence = sequence,
            ImportId = importId,
            WindowStart = winStart,
            WindowEnd = winEnd,
            Completeness = completeness,
            CompletenessReason = string.IsNullOrWhiteSpace(reason) ? null : reason,
            Attribution = attribution,
            Input = counters.Input,
            Output = counters.Output,
            Reasoning = counters.Reasoning,
            CacheRead = counters.CacheRead,
            CacheWrite = counters.CacheWrite,
            Synthetic = synthetic,
            RequestKey = requestKey
        };
    }

    private static string TeacherDedupKey(string routerId, TeacherInput input)
    {
        var kindKey = input.MeasurementKind == "cumulative_snapshot"
            ? $"snap:{input.SeriesId}:{input.Sequence}"
            : $"entry:{input.RequestKey}";
        return $"t1:{routerId}:{input.ProjectId}:{input.SessionId:N}:{kindKey}";
    }

    private static string TeacherPayloadHash(TeacherInput i)
    {
        var obj = new JsonObject
        {
            ["projectId"] = i.ProjectId,
            ["sessionId"] = i.SessionId,
            ["taskId"] = i.TaskId,
            ["teacherClient"] = i.TeacherClient,
            ["teacherModel"] = i.TeacherModel,
            ["provider"] = i.Provider,
            ["measurementKind"] = i.MeasurementKind,
            ["seriesId"] = i.SeriesId,
            ["sequence"] = i.Sequence,
            ["windowStart"] = i.WindowStart.ToString("O"),
            ["windowEnd"] = i.WindowEnd.ToString("O"),
            ["completeness"] = i.Completeness,
            ["attribution"] = i.Attribution,
            ["input"] = i.Input,
            ["output"] = i.Output,
            ["reasoning"] = i.Reasoning,
            ["cacheRead"] = i.CacheRead,
            ["cacheWrite"] = i.CacheWrite,
            ["synthetic"] = i.Synthetic
        };
        var text = obj.ToJsonString();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private async Task<(DevelopmentTeacherUsage Record, bool Created, bool Conflicting)> CreateTeacherRowFromInputAsync(
        string routerId, TeacherInput input, CancellationToken ct)
    {
        var dedup = TeacherDedupKey(routerId, input);
        var hash = TeacherPayloadHash(input);
        var existing = await _db.DevelopmentTeacherUsage.FirstOrDefaultAsync(r => r.DedupKey == dedup, ct);
        if (existing is not null)
        {
            if (existing.ImportPayloadHash == hash)
                return (existing, false, false);
            return (existing, false, true);
        }
        var row = new DevelopmentTeacherUsage
        {
            RouterId = routerId,
            DedupKey = dedup,
            ProjectId = input.ProjectId,
            SessionId = input.SessionId,
            TaskId = input.TaskId,
            TeacherClient = input.TeacherClient,
            TeacherModel = input.TeacherModel,
            Provider = input.Provider,
            MeasurementSource = input.MeasurementSource,
            SeriesId = input.SeriesId,
            MeasurementKind = input.MeasurementKind,
            Sequence = input.Sequence,
            ImportId = input.ImportId,
            WindowStart = input.WindowStart,
            WindowEnd = input.WindowEnd,
            Completeness = input.Completeness,
            CompletenessReason = input.CompletenessReason,
            UserReported = true,
            Synthetic = input.Synthetic,
            Attribution = input.Attribution,
            UsageMappingVersion = UsageMappingVersion,
            RawInput = input.Input,
            RawOutput = input.Output,
            RawReasoning = input.Reasoning,
            RawCacheRead = input.CacheRead,
            RawCacheWrite = input.CacheWrite,
            TotalTokens = MappingTotal(input.Input, input.Output),
            ImportPayloadHash = hash,
            RecordedAt = DateTimeOffset.UtcNow
        };
        _db.DevelopmentTeacherUsage.Add(row);
        return (row, true, false);
    }

    public async Task<JsonObject> AddBridgeTeacherUsageAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (auth.CredentialId is null && !auth.IsAdmin)
            throw new DevelopmentApiException(403, "bridge_credential_required", "teacher telemetry requires a project-scoped bridge credential");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "projectId", "sessionId", "teacherClient", "teacherModel", "provider", "windowStart", "windowEnd",
            "attribution", "measurementKind", "seriesId", "sequence", "completeness", "completenessReason",
            "idempotencyKey", "input", "output", "reasoning", "cacheRead", "cacheWrite"
        };
        foreach (var kv in body)
        {
            if (ConversationKeys.Contains(kv.Key))
                throw new DevelopmentApiException(400, "conversation_text_not_allowed", $"teacher telemetry contains disallowed field '{kv.Key}'");
            if (!allowed.Contains(kv.Key))
                throw new DevelopmentApiException(400, "unknown_field", $"unknown teacher telemetry field '{kv.Key}'");
        }
        string NeedString(string key, string code)
        {
            if (body[key] is not JsonValue v || !v.TryGetValue<string>(out var s))
                throw new DevelopmentApiException(400, code, $"{key} must be a string");
            return s;
        }
        var projectId = RequireProjectId(NeedString("projectId", "project_required"));
        if (!auth.CanAccessProject(projectId))
            throw new DevelopmentApiException(403, "project_scope_denied", "credential is not scoped to this project");
        var sessionId = NeedString("sessionId", "session_required");
        var teacherClient = NeedString("teacherClient", "invalid_teacher_client").Trim().ToLowerInvariant();
        if (teacherClient is not ("codex" or "opencode"))
            throw new DevelopmentApiException(400, "invalid_teacher_client", "teacherClient must be codex or opencode for bridge telemetry");
        var measurementSource = $"{teacherClient}-bridge";
        string teacherModel;
        if (!body.ContainsKey("teacherModel") || body["teacherModel"] is null)
            teacherModel = teacherClient;
        else
            teacherModel = ParseSafeLabel(NeedString("teacherModel", "invalid_teacher"), "teacherModel", 256, "invalid_teacher");
        string? provider = null;
        if (body.TryGetPropertyValue("provider", out var provNode) && provNode is not null)
        {
            var p = ParseSafeLabel(NeedString("provider", "invalid_teacher"), "provider", 64, "invalid_teacher", required: false);
            if (!string.IsNullOrWhiteSpace(p)) provider = p;
        }
        JsonObject normalized = new()
        {
            ["projectId"] = projectId,
            ["sessionId"] = sessionId,
            ["teacherClient"] = teacherClient,
            ["teacherModel"] = teacherModel,
            ["attribution"] = "session",
            ["measurementKind"] = "manual_total"
        };
        if (provider is not null) normalized["provider"] = provider;
        if (!string.Equals(NeedString("attribution", "invalid_attribution").Trim(), "session", StringComparison.OrdinalIgnoreCase))
            throw new DevelopmentApiException(400, "invalid_attribution", "bridge telemetry attribution must be session");
        if (!string.Equals(NeedString("measurementKind", "invalid_measurement_kind").Trim(), "manual_total", StringComparison.OrdinalIgnoreCase))
            throw new DevelopmentApiException(400, "invalid_measurement_kind", "bridge telemetry measurementKind must be manual_total");
        var seriesId = NeedString("seriesId", "invalid_series_id").Trim();
        var seriesPrefix = $"{teacherClient}-";
        if (seriesId.Length > 128 || !seriesId.StartsWith(seriesPrefix, StringComparison.Ordinal) || !SafeTokenRx.IsMatch(seriesId))
            throw new DevelopmentApiException(400, "invalid_series_id", $"seriesId must be a safe {seriesPrefix}* identifier");
        long sequence = 0;
        if (body.TryGetPropertyValue("sequence", out var seqNode) && seqNode is not null)
        {
            if (seqNode is not JsonValue seqV || !seqV.TryGetValue<long>(out sequence) || sequence < 0)
                throw new DevelopmentApiException(400, "invalid_sequence", "sequence must be an integer >= 0");
        }
        normalized["seriesId"] = seriesId;
        normalized["sequence"] = sequence;
        normalized["windowStart"] = NeedString("windowStart", "window_required");
        normalized["windowEnd"] = NeedString("windowEnd", "window_required");
        var completeness = body.ContainsKey("completeness") ? NeedString("completeness", "invalid_completeness").Trim().ToLowerInvariant() : "partial";
        if (completeness is "" or "complete") completeness = "partial";
        if (completeness is not ("partial" or "incomplete"))
            throw new DevelopmentApiException(400, "invalid_completeness", "bridge telemetry completeness must be partial or incomplete");
        normalized["completeness"] = completeness;
        if (body.TryGetPropertyValue("completenessReason", out var reasonNode) && reasonNode is not null)
            normalized["completenessReason"] = NeedString("completenessReason", "invalid_completeness_reason");
        var requestKey = NeedString("idempotencyKey", "invalid_idempotency_key").Trim();
        if (requestKey.Length == 0 || requestKey.Length > 128 || !SafeTokenRx.IsMatch(requestKey))
            throw new DevelopmentApiException(400, "invalid_idempotency_key", "idempotencyKey must be a safe token");
        foreach (var counter in new[] { "input", "output", "reasoning", "cacheRead", "cacheWrite" })
            if (body.TryGetPropertyValue(counter, out var cNode) && cNode is not null)
                normalized[counter] = cNode.DeepClone();
        var input = await ValidateTeacherInputAsync(normalized, auth, measurementSource, null, requestKey, null, ct);
        var settings = await GetSettingsAsync(ct);
        await TaskGate.WaitAsync(ct);
        try
        {
            var (row, created, conflict) = await CreateTeacherRowFromInputAsync(settings.RouterId, input, ct);
            if (conflict)
                throw new DevelopmentApiException(409, "duplicate_conflict", "a bridge teacher usage record with the same identity exists with different values");
            if (created) await _db.SaveChangesAsync(ct);
            return new JsonObject
            {
                ["record"] = TeacherUsageToJson(row),
                ["created"] = created,
                ["deduplicated"] = !created,
                ["source"] = measurementSource,
                ["completeSavingsEligible"] = false
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> AddTeacherUsageAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "teacher usage entry requires local administration");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "projectId", "sessionId", "taskId", "teacherClient", "teacherModel", "provider", "measurementKind",
            "seriesId", "sequence", "importId", "idempotencyKey", "entryId", "windowStart", "windowEnd",
            "completeness", "completenessReason", "attribution", "input", "output", "reasoning", "cacheRead",
            "cacheWrite", "total", "synthetic"
        };
        foreach (var kv in body)
        {
            if (ConversationKeys.Contains(kv.Key))
                throw new DevelopmentApiException(400, "conversation_text_not_allowed", $"teacher usage entry contains disallowed field '{kv.Key}'");
            if (!allowed.Contains(kv.Key))
                throw new DevelopmentApiException(400, "unknown_field", $"unknown teacher usage field '{kv.Key}'");
        }
        var settings = await GetSettingsAsync(ct);
        var requestKeyRaw = body["idempotencyKey"]?.GetValue<string>() ?? body["entryId"]?.GetValue<string>();
        var requestKey = "auto:" + Guid.NewGuid().ToString("N");
        if (!string.IsNullOrWhiteSpace(requestKeyRaw))
        {
            requestKey = requestKeyRaw.Trim();
            if (requestKey.Length > 128 || !SafeTokenRx.IsMatch(requestKey))
                throw new DevelopmentApiException(400, "invalid_idempotency_key", "idempotencyKey must be a safe token");
        }
        var input = await ValidateTeacherInputAsync(body, auth, "manual", body["importId"]?.GetValue<string>(), requestKey, null, ct);
        await TaskGate.WaitAsync(ct);
        try
        {
            var (row, created, conflict) = await CreateTeacherRowFromInputAsync(settings.RouterId, input, ct);
            if (conflict)
                throw new DevelopmentApiException(409, "duplicate_conflict", "a teacher usage record with the same identity exists with different values");
            if (created) await _db.SaveChangesAsync(ct);
            return new JsonObject
            {
                ["record"] = TeacherUsageToJson(row),
                ["created"] = created,
                ["deduplicated"] = !created
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> ImportTeacherUsageAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "teacher usage import requires local administration");
        RejectConversationKeys(body, "teacher usage import");
        var allowedTop = new HashSet<string>(StringComparer.Ordinal) { "format", "version", "importId", "source", "exportedAt", "defaults", "entries" };
        foreach (var kv in body)
        {
            if (!allowedTop.Contains(kv.Key))
                throw new DevelopmentApiException(400, "invalid_import", $"unknown import field '{kv.Key}'");
        }
        if (body["format"] is not null && (body["format"]?.GetValue<string>() ?? "") != "guided-teacher-usage-v1")
            throw new DevelopmentApiException(400, "unsupported_format", "format must be guided-teacher-usage-v1");
        if (body["version"] is not JsonValue vv || !vv.TryGetValue<int>(out var version) || version != 1)
            throw new DevelopmentApiException(400, "unsupported_version", "teacher usage import version must be 1");
        var importId = (body["importId"]?.GetValue<string>() ?? "").Trim();
        if (importId.Length == 0 || importId.Length > 128 || !SafeTokenRx.IsMatch(importId))
            throw new DevelopmentApiException(400, "import_id_required", "importId must be a safe stable identifier");
        var defaults = body["defaults"] as JsonObject ?? new JsonObject();
        RejectConversationKeys(defaults, "import defaults");
        var allowedDefaults = new HashSet<string>(StringComparer.Ordinal)
        {
            "projectId", "teacherClient", "teacherModel", "provider", "measurementKind", "seriesId", "completeness", "synthetic"
        };
        foreach (var kv in defaults)
            if (!allowedDefaults.Contains(kv.Key))
                throw new DevelopmentApiException(400, "invalid_import", $"unknown defaults field '{kv.Key}'");
        if (body["entries"] is not JsonArray entries || entries.Count == 0 || entries.Count > 500)
            throw new DevelopmentApiException(400, "entries_required", "entries must contain 1..500 teacher usage records");
        var allowedEntry = new HashSet<string>(StringComparer.Ordinal)
        {
            "projectId", "sessionId", "taskId", "teacherClient", "teacherModel", "provider", "measurementKind",
            "seriesId", "sequence", "importId", "entryId", "windowStart", "windowEnd", "completeness",
            "completenessReason", "attribution", "input", "output", "reasoning", "cacheRead", "cacheWrite",
            "total", "synthetic"
        };
        var settings = await GetSettingsAsync(ct);
        var validated = new List<TeacherInput>();
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not JsonObject rawEntry)
                throw new DevelopmentApiException(400, "invalid_import", $"entries[{i}] must be an object");
            RejectConversationKeys(rawEntry, $"entries[{i}]");
            foreach (var kv in rawEntry)
                if (!allowedEntry.Contains(kv.Key))
                    throw new DevelopmentApiException(400, "invalid_import", $"entries[{i}] has unknown field '{kv.Key}'");
            var merged = (JsonObject)defaults.DeepClone();
            foreach (var kv in rawEntry) merged[kv.Key] = kv.Value?.DeepClone();
            var entryKey = rawEntry["entryId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(entryKey))
                entryKey = $"e{i}";
            else
            {
                entryKey = entryKey.Trim();
                if (entryKey.Length > 128 || !SafeTokenRx.IsMatch(entryKey))
                    throw new DevelopmentApiException(400, "invalid_entry_id", $"entries[{i}].entryId is not a safe token");
            }
            var requestKey = $"import:{importId}:{entryKey}";
            var entryImportId = rawEntry["importId"]?.GetValue<string>();
            var input = await ValidateTeacherInputAsync(merged, auth, "import", string.IsNullOrWhiteSpace(entryImportId) ? importId : entryImportId, requestKey, null, ct);
            validated.Add(input);
        }
        await TaskGate.WaitAsync(ct);
        try
        {
            var createdRows = new List<DevelopmentTeacherUsage>();
            var results = new JsonArray();
            int created = 0, deduplicated = 0;
            var seenInBatch = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var input in validated)
            {
                var hash = TeacherPayloadHash(input);
                var dedup = TeacherDedupKey(settings.RouterId, input);
                if (seenInBatch.TryGetValue(dedup, out var firstHash))
                {
                    if (firstHash != hash)
                        throw new DevelopmentApiException(409, "duplicate_conflict", "import contains conflicting entries for the same identity");
                    deduplicated++;
                    continue;
                }
                seenInBatch[dedup] = hash;
                var (row, wasCreated, conflict) = await CreateTeacherRowFromInputAsync(settings.RouterId, input, ct);
                if (conflict)
                    throw new DevelopmentApiException(409, "duplicate_conflict", $"import entry conflicts with an existing teacher usage record ({dedup})");
                if (wasCreated)
                {
                    created++;
                    createdRows.Add(row);
                }
                else
                {
                    deduplicated++;
                }
                results.Add(new JsonObject { ["id"] = row.Id, ["created"] = wasCreated, ["deduplicated"] = !wasCreated });
            }
            if (createdRows.Count > 0) await _db.SaveChangesAsync(ct);
            return new JsonObject
            {
                ["importId"] = importId,
                ["created"] = created,
                ["deduplicated"] = deduplicated,
                ["total"] = validated.Count,
                ["records"] = results,
                ["userReported"] = true
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> CorrectTeacherUsageAsync(Guid id, JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "teacher usage correction requires local administration");
        var original = await _db.DevelopmentTeacherUsage.FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "teacher_usage_not_found", "teacher usage record not found");
        if (original.SupersededById is not null)
            throw new DevelopmentApiException(409, "already_superseded", $"record was already corrected; correct the latest record {original.SupersededById}");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "idempotencyKey", "windowStart", "windowEnd", "completeness", "completenessReason",
            "input", "output", "reasoning", "cacheRead", "cacheWrite", "total", "synthetic"
        };
        foreach (var kv in body)
        {
            if (ConversationKeys.Contains(kv.Key))
                throw new DevelopmentApiException(400, "conversation_text_not_allowed", $"correction contains disallowed field '{kv.Key}'");
            if (!allowed.Contains(kv.Key))
                throw new DevelopmentApiException(400, "unknown_field", $"unknown correction field '{kv.Key}'");
        }
        var settings = await GetSettingsAsync(ct);
        var keyRaw = body["idempotencyKey"]?.GetValue<string>();
        var requestKey = string.IsNullOrWhiteSpace(keyRaw) ? Guid.NewGuid().ToString("N") : keyRaw.Trim();
        if (requestKey.Length > 128 || !SafeTokenRx.IsMatch(requestKey))
            throw new DevelopmentApiException(400, "invalid_idempotency_key", "idempotencyKey must be a safe token");
        var input = await ValidateTeacherInputAsync(body, auth, original.MeasurementSource, original.ImportId, requestKey, original, ct);
        await TaskGate.WaitAsync(ct);
        try
        {
            var dedup = $"t1:{settings.RouterId}:{input.ProjectId}:{input.SessionId:N}:corr:{original.Id:N}:{input.RequestKey}";
            var hash = TeacherPayloadHash(input);
            var existingByKey = await _db.DevelopmentTeacherUsage.FirstOrDefaultAsync(r => r.DedupKey == dedup, ct);
            if (existingByKey is not null)
            {
                if (existingByKey.ImportPayloadHash != hash)
                    throw new DevelopmentApiException(409, "duplicate_conflict", "a correction with this idempotency key exists with different values");
                return new JsonObject
                {
                    ["record"] = TeacherUsageToJson(existingByKey),
                    ["supersededId"] = original.Id,
                    ["created"] = false,
                    ["deduplicated"] = true
                };
            }
            var row = new DevelopmentTeacherUsage
            {
                RouterId = settings.RouterId,
                DedupKey = dedup,
                ProjectId = original.ProjectId,
                SessionId = original.SessionId,
                TaskId = original.TaskId,
                TeacherClient = original.TeacherClient,
                TeacherModel = original.TeacherModel,
                Provider = original.Provider,
                MeasurementSource = original.MeasurementSource,
                SeriesId = original.SeriesId,
                MeasurementKind = original.MeasurementKind,
                Sequence = original.Sequence,
                ImportId = original.ImportId,
                WindowStart = input.WindowStart,
                WindowEnd = input.WindowEnd,
                Completeness = input.Completeness,
                CompletenessReason = input.CompletenessReason,
                UserReported = true,
                Synthetic = input.Synthetic,
                Attribution = original.Attribution,
                UsageMappingVersion = UsageMappingVersion,
                RawInput = input.Input,
                RawOutput = input.Output,
                RawReasoning = input.Reasoning,
                RawCacheRead = input.CacheRead,
                RawCacheWrite = input.CacheWrite,
                TotalTokens = MappingTotal(input.Input, input.Output),
                CorrectsId = original.Id,
                ImportPayloadHash = hash,
                RecordedAt = DateTimeOffset.UtcNow
            };
            _db.DevelopmentTeacherUsage.Add(row);
            original.SupersededById = row.Id;
            await _db.SaveChangesAsync(ct);
            return new JsonObject
            {
                ["record"] = TeacherUsageToJson(row),
                ["supersededId"] = original.Id,
                ["created"] = true
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    public async Task<JsonObject> DeleteTeacherUsageAsync(Guid id, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "teacher usage deletion requires local administration");
        var row = await _db.DevelopmentTeacherUsage.FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "teacher_usage_not_found", "teacher usage record not found");
        if (row.CorrectsId is { } correctedId)
        {
            var prev = await _db.DevelopmentTeacherUsage.FirstOrDefaultAsync(r => r.Id == correctedId, ct);
            if (prev is not null && prev.SupersededById == row.Id)
                prev.SupersededById = null;
        }
        _db.DevelopmentTeacherUsage.Remove(row);
        await _db.SaveChangesAsync(ct);
        return new JsonObject { ["deleted"] = true, ["id"] = id };
    }

    public async Task<JsonObject> ListTeacherUsageAsync(string? projectId, Guid? sessionId, int limit, int offset, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(projectId) && !auth.IsAdmin)
            projectId = auth.ProjectId;
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            projectId = RequireProjectId(projectId);
            if (!auth.CanAccessProject(projectId))
                throw new DevelopmentApiException(403, "project_scope_denied", "credential is not scoped to this project");
        }
        var query = _db.DevelopmentTeacherUsage.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(projectId)) query = query.Where(r => r.ProjectId == projectId);
        if (sessionId is not null) query = query.Where(r => r.SessionId == sessionId);
        var rows = await query.ToListAsync(ct);
        rows = rows.OrderByDescending(r => r.RecordedAt).ToList();
        limit = Math.Clamp(limit <= 0 ? 100 : limit, 1, 500);
        offset = Math.Max(0, offset);
        var page = rows.Skip(offset).Take(limit).ToList();
        var arr = new JsonArray();
        foreach (var r in page) arr.Add(TeacherUsageToJson(r));
        return new JsonObject
        {
            ["total"] = rows.Count,
            ["limit"] = limit,
            ["offset"] = offset,
            ["records"] = arr,
            ["userReported"] = true,
            ["note"] = "Teacher usage is user-reported/imported; no conversation text is stored."
        };
    }

    private sealed class TeacherUsageEval
    {
        public bool Available;
        public bool Complete;
        public bool Mixed;
        public bool MappingVersionOk = true;
        public string Completeness = "incomplete";
        public string? Reason;
        public string? TeacherClient;
        public string? TeacherModel;
        public string? Provider;
        public long Input;
        public long Output;
        public long Reasoning;
        public long CacheRead;
        public long CacheWrite;
        public long Total;
        public bool UserReported;
        public List<string> Sources = [];
        public List<Guid> EffectiveIds = [];
        public int EffectiveCount;
        public string Attribution = "session";
        public bool MissingCounters;
        public bool Bridge;
    }

    private static bool IsBridgeSource(string? source) =>
        string.Equals(source, "codex-bridge", StringComparison.Ordinal) ||
        string.Equals(source, "opencode-bridge", StringComparison.Ordinal);

    private static string TeacherSourceLabel(TeacherUsageEval eval)
    {
        if (!eval.Available) return "missing";
        if (eval.Bridge && eval.Sources.Any(s => !IsBridgeSource(s))) return "mixed";
        var bridgeSources = eval.Sources.Where(IsBridgeSource).Distinct().OrderBy(x => x).ToList();
        if (bridgeSources.Count == 1) return bridgeSources[0];
        if (bridgeSources.Count > 1) return string.Join("+", bridgeSources);
        return "manual";
    }

    private static TeacherUsageEval EvaluateTeacherRows(IEnumerable<DevelopmentTeacherUsage> rows)
    {
        var eval = new TeacherUsageEval();
        var effective = rows.Where(r => r.SupersededById is null).OrderBy(r => r.RecordedAt).ToList();
        if (effective.Count == 0)
        {
            eval.Reason = "teacher_usage_missing";
            return eval;
        }
        eval.Available = true;
        eval.Complete = true;
        eval.Completeness = "complete";
        eval.Reason = null;
        eval.EffectiveCount = effective.Count;
        eval.EffectiveIds = effective.Select(r => r.Id).ToList();
        eval.Sources = effective.Select(r => r.MeasurementSource).Distinct().OrderBy(x => x).ToList();
        eval.Bridge = eval.Sources.Any(IsBridgeSource);
        eval.UserReported = effective.Any(r => r.UserReported);
        eval.Attribution = effective.All(r => r.Attribution == "task") ? "task" : "session";
        var bindings = effective.Select(r => (Client: r.TeacherClient, Model: r.TeacherModel, Provider: r.Provider ?? "")).Distinct().ToList();
        if (bindings.Count > 1)
        {
            eval.Mixed = true;
            eval.Complete = false;
            eval.Completeness = "mixed";
            eval.Reason = "mixed_teacher_models";
        }
        else
        {
            eval.TeacherClient = bindings[0].Client;
            eval.TeacherModel = bindings[0].Model;
            eval.Provider = string.IsNullOrWhiteSpace(bindings[0].Provider) ? null : bindings[0].Provider;
        }
        if (effective.Any(r => r.UsageMappingVersion != UsageMappingVersion))
        {
            eval.MappingVersionOk = false;
            eval.Complete = false;
            if (eval.Reason is null) { eval.Completeness = "incomplete"; eval.Reason = "counting_convention_mismatch"; }
        }
        if (effective.Any(r => IsBridgeSource(r.MeasurementSource)))
        {
            eval.Complete = false;
            if (eval.Reason is null)
            {
                eval.Completeness = "partial";
                eval.Reason = "bridge_usage_partial";
            }
        }
        // Cumulative snapshots: latest per series; manual totals: sum all effective rows.
        var selected = new List<DevelopmentTeacherUsage>();
        var cumulativeGroups = effective.Where(r => r.MeasurementKind == "cumulative_snapshot").GroupBy(r => r.SeriesId);
        foreach (var group in cumulativeGroups)
        {
            var ordered = group.OrderBy(r => r.Sequence).ThenBy(r => r.WindowEnd).ThenBy(r => r.RecordedAt).ToList();
            if (ordered.Select(r => r.Sequence).Distinct().Count() != ordered.Count)
            {
                eval.Complete = false;
                if (eval.Reason is null) { eval.Completeness = "incomplete"; eval.Reason = "duplicate_snapshot_sequence"; }
            }
            long? prev = null;
            foreach (var snap in ordered)
            {
                if (snap.Completeness != "complete")
                {
                    eval.Complete = false;
                    if (eval.Reason is null)
                    {
                        eval.Completeness = TeacherCompleteness.Contains(snap.Completeness) ? snap.Completeness : "incomplete";
                        eval.Reason = snap.CompletenessReason ?? $"snapshot_{snap.Completeness}";
                    }
                }
                if (snap.RawInput.HasValue && snap.RawOutput.HasValue)
                {
                    var t = snap.RawInput.Value + snap.RawOutput.Value;
                    if (prev.HasValue && t < prev.Value)
                    {
                        eval.Complete = false;
                        if (eval.Reason is null) { eval.Completeness = "reset"; eval.Reason = "reset_detected"; }
                    }
                    prev = t;
                }
            }
            selected.Add(ordered[^1]);
        }
        foreach (var manual in effective.Where(r => r.MeasurementKind != "cumulative_snapshot"))
        {
            selected.Add(manual);
            if (manual.Completeness != "complete")
            {
                eval.Complete = false;
                if (eval.Reason is null)
                {
                    eval.Completeness = TeacherCompleteness.Contains(manual.Completeness) ? manual.Completeness : "incomplete";
                    eval.Reason = manual.CompletenessReason ?? $"manual_{manual.Completeness}";
                }
            }
        }
        long input = 0, output = 0, reasoning = 0, cacheRead = 0, cacheWrite = 0;
        bool missingCounters = false;
        foreach (var r in selected)
        {
            if (!r.RawInput.HasValue || !r.RawOutput.HasValue)
            {
                missingCounters = true;
                eval.MissingCounters = true;
                eval.Complete = false;
                if (eval.Reason is null) { eval.Completeness = "incomplete"; eval.Reason = "missing_teacher_counters"; }
                continue;
            }
            input += r.RawInput.Value;
            output += r.RawOutput.Value;
            reasoning += r.RawReasoning ?? 0;
            cacheRead += r.RawCacheRead ?? 0;
            cacheWrite += r.RawCacheWrite ?? 0;
        }
        eval.Input = input;
        eval.Output = output;
        eval.Reasoning = reasoning;
        eval.CacheRead = cacheRead;
        eval.CacheWrite = cacheWrite;
        eval.Total = MappingTotal(input, output);
        if (!eval.Complete)
        {
            if (string.IsNullOrEmpty(eval.Completeness) || eval.Completeness == "complete")
                eval.Completeness = eval.Mixed ? "mixed" : "incomplete";
            if (eval.Reason is null) eval.Reason = "incomplete_teacher_usage";
        }
        return eval;
    }

    // ==================== BASELINES / RATES ====================

    private sealed class BaselineStats
    {
        public int SuccessfulRuns;
        public int FailedRuns;
        public int IncompleteRuns;
        public long? MedianTotal;
        public long? MedianInput;
        public long? MedianOutput;
        public long? MedianCacheRead;
        public long? MedianCacheWrite;
        public long FailedTokens;
        public int FailedWithUsage;
        public List<string> SuccessfulRunIds = [];
    }

    private static double? MedianNullable(IEnumerable<long?> values)
    {
        var list = values.Where(v => v.HasValue).Select(v => (double)v!.Value).OrderBy(v => v).ToList();
        if (list.Count == 0) return null;
        var mid = list.Count / 2;
        return list.Count % 2 == 1 ? list[mid] : (list[mid - 1] + list[mid]) / 2.0;
    }

    private static long? MedianLong(IEnumerable<long?> values)
    {
        var med = MedianNullable(values);
        if (med is null) return null;
        return (long)Math.Round(med.Value, MidpointRounding.AwayFromZero);
    }

    private static BaselineStats ComputeBaselineStats(IEnumerable<DevelopmentBaselineRun> runs)
    {
        var list = runs.ToList();
        var stats = new BaselineStats();
        var passed = list.Where(r => r.Outcome == "passed" && r.TotalTokens.HasValue).ToList();
        stats.SuccessfulRuns = passed.Count;
        stats.SuccessfulRunIds = passed.OrderBy(r => r.OrderIndex).Select(r => r.RunId).ToList();
        stats.FailedRuns = list.Count(r => r.Outcome == "failed");
        stats.IncompleteRuns = list.Count(r => r.Outcome == "incomplete" || (r.Outcome == "passed" && !r.TotalTokens.HasValue));
        stats.MedianTotal = MedianLong(passed.Select(r => r.TotalTokens));
        stats.MedianInput = MedianLong(passed.Select(r => r.RawInput));
        stats.MedianOutput = MedianLong(passed.Select(r => r.RawOutput));
        stats.MedianCacheRead = MedianLong(passed.Select(r => r.RawCacheRead.HasValue ? (long?)r.RawCacheRead.Value : null));
        stats.MedianCacheWrite = MedianLong(passed.Select(r => r.RawCacheWrite.HasValue ? (long?)r.RawCacheWrite.Value : null));
        var failed = list.Where(r => r.Outcome == "failed");
        stats.FailedWithUsage = failed.Count(r => r.TotalTokens.HasValue);
        stats.FailedTokens = failed.Where(r => r.TotalTokens.HasValue).Sum(r => r.TotalTokens!.Value);
        return stats;
    }

    private JsonObject BaselineRunToJson(DevelopmentBaselineRun r) => new()
    {
        ["id"] = r.Id,
        ["runId"] = r.RunId,
        ["outcome"] = r.Outcome,
        ["input"] = r.RawInput,
        ["output"] = r.RawOutput,
        ["reasoning"] = r.RawReasoning,
        ["cacheRead"] = r.RawCacheRead,
        ["cacheWrite"] = r.RawCacheWrite,
        ["total"] = r.TotalTokens,
        ["completedAt"] = r.CompletedAt?.ToUniversalTime().ToString("O"),
        ["failureReason"] = r.FailureReason,
        ["orderIndex"] = r.OrderIndex
    };

    private JsonObject BaselineToJson(DevelopmentBaseline b, List<DevelopmentBaselineRun> runs)
    {
        var stats = ComputeBaselineStats(runs);
        var runArr = new JsonArray();
        foreach (var r in runs.OrderBy(r => r.OrderIndex)) runArr.Add(BaselineRunToJson(r));
        return new JsonObject
        {
            ["id"] = b.Id,
            ["projectId"] = b.ProjectId,
            ["label"] = b.Label,
            ["teacherClient"] = b.TeacherClient,
            ["teacherModel"] = b.TeacherModel,
            ["provider"] = b.Provider,
            ["countingConvention"] = b.CountingConvention,
            ["teacherEffort"] = b.TeacherEffort,
            ["startingRevision"] = b.StartingRevision,
            ["goalFingerprint"] = b.GoalFingerprint,
            ["method"] = b.Method,
            ["notes"] = b.Notes,
            ["synthetic"] = b.Synthetic,
            ["createdAt"] = b.CreatedAt.ToUniversalTime().ToString("O"),
            ["updatedAt"] = b.UpdatedAt.ToUniversalTime().ToString("O"),
            ["stats"] = new JsonObject
            {
                ["successfulRuns"] = stats.SuccessfulRuns,
                ["failedRuns"] = stats.FailedRuns,
                ["incompleteRuns"] = stats.IncompleteRuns,
                ["failedRunsWithUsage"] = stats.FailedWithUsage,
                ["failedTokens"] = stats.FailedTokens,
                ["medianTotal"] = stats.MedianTotal,
                ["medianInput"] = stats.MedianInput,
                ["medianOutput"] = stats.MedianOutput,
                ["medianCacheRead"] = stats.MedianCacheRead,
                ["medianCacheWrite"] = stats.MedianCacheWrite,
                ["successfulRunIds"] = DevelopmentJson.StringArray(stats.SuccessfulRunIds)
            },
            ["runs"] = runArr
        };
    }

    public async Task<JsonObject> CreateBaselineAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "baseline edits require local administration");
        RejectConversationKeys(body, "baseline");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "projectId", "label", "teacherClient", "teacherModel", "provider", "countingConvention",
            "teacherEffort", "startingRevision", "goalFingerprint", "method", "notes", "synthetic", "runs"
        };
        foreach (var kv in body)
            if (!allowed.Contains(kv.Key))
                throw new DevelopmentApiException(400, "unknown_field", $"unknown baseline field '{kv.Key}'");
        var projectId = RequireProjectId(body["projectId"]?.GetValue<string>());
        var label = DevelopmentRedactor.Redact(body["label"]?.GetValue<string>(), 160).Trim();
        if (label.Length == 0) throw new DevelopmentApiException(400, "label_required", "label is required");
        var teacherClient = ParseSafeLabel(body["teacherClient"]?.GetValue<string>(), "teacherClient", 64, "invalid_baseline");
        var teacherModel = ParseSafeLabel(body["teacherModel"]?.GetValue<string>(), "teacherModel", 256, "invalid_baseline");
        var provider = body["provider"] is not null
            ? ParseSafeLabel(body["provider"]?.GetValue<string>(), "provider", 64, "invalid_baseline", required: false)
            : null;
        if (string.IsNullOrWhiteSpace(provider)) provider = null;
        var convention = ParseSafeLabel(body["countingConvention"]?.GetValue<string>() ?? UsageMappingName, "countingConvention", 64, "invalid_baseline");
        string? baselineTeacherEffort = null;
        if (body["teacherEffort"] is { } teNode)
            baselineTeacherEffort = DevelopmentPolicy.ValidateTeacherEffort(teNode);
        var startingRevision = (body["startingRevision"]?.GetValue<string>() ?? "").Trim();
        if (startingRevision.Length == 0 || startingRevision.Length > 128 || startingRevision.Any(c => c < 32))
            throw new DevelopmentApiException(400, "starting_revision_required", "startingRevision is required");
        var goalFingerprint = (body["goalFingerprint"]?.GetValue<string>() ?? "").Trim();
        if (goalFingerprint.Length == 0 || goalFingerprint.Length > 128 || !SafeTokenRx.IsMatch(goalFingerprint))
            throw new DevelopmentApiException(400, "goal_fingerprint_required", "goalFingerprint is required");
        var method = (body["method"]?.GetValue<string>() ?? "historical").Trim().ToLowerInvariant();
        if (method is not ("historical" or "benchmark"))
            throw new DevelopmentApiException(400, "invalid_method", "method must be historical or benchmark");
        var notes = DevelopmentRedactor.Redact(body["notes"]?.GetValue<string>(), 500).Trim();
        bool synthetic = body["synthetic"] is JsonValue synV && synV.TryGetValue<bool>(out var synB) && synB;
        if (body["runs"] is not JsonArray runArr || runArr.Count == 0 || runArr.Count > 100)
            throw new DevelopmentApiException(400, "runs_required", "runs must contain 1..100 baseline runs");
        var allowedRun = new HashSet<string>(StringComparer.Ordinal)
        {
            "runId", "outcome", "input", "output", "reasoning", "cacheRead", "cacheWrite", "total",
            "completedAt", "failureReason"
        };
        var runIds = new HashSet<string>(StringComparer.Ordinal);
        var runs = new List<DevelopmentBaselineRun>();
        for (int i = 0; i < runArr.Count; i++)
        {
            if (runArr[i] is not JsonObject raw)
                throw new DevelopmentApiException(400, "invalid_baseline_run", $"runs[{i}] must be an object");
            foreach (var kv in raw)
            {
                if (ConversationKeys.Contains(kv.Key))
                    throw new DevelopmentApiException(400, "conversation_text_not_allowed", $"runs[{i}] has disallowed field '{kv.Key}'");
                if (!allowedRun.Contains(kv.Key))
                    throw new DevelopmentApiException(400, "invalid_baseline_run", $"runs[{i}] has unknown field '{kv.Key}'");
            }
            var runId = (raw["runId"]?.GetValue<string>() ?? "").Trim();
            if (runId.Length == 0 || runId.Length > 160 || runId.Any(c => c < 32))
                throw new DevelopmentApiException(400, "run_id_required", $"runs[{i}].runId is required");
            if (!runIds.Add(runId))
                throw new DevelopmentApiException(400, "duplicate_run_id", $"duplicate baseline runId '{runId}'");
            var outcome = (raw["outcome"]?.GetValue<string>() ?? "passed").Trim().ToLowerInvariant();
            if (outcome is not ("passed" or "failed" or "incomplete"))
                throw new DevelopmentApiException(400, "invalid_baseline_run", "run outcome must be passed, failed or incomplete");
            var counters = new Dictionary<string, long?>();
            foreach (var key in new[] { "input", "output", "reasoning", "cacheRead", "cacheWrite", "total" })
            {
                long? val = null;
                if (raw.TryGetPropertyValue(key, out var node) && node is not null)
                {
                    if (node is not JsonValue jv || !jv.TryGetValue<long>(out var n) || n < 0)
                        throw new DevelopmentApiException(400, "invalid_baseline_run", $"{key} must be a non-negative integer");
                    val = n;
                }
                counters[key] = val;
            }
            var input = counters["input"];
            var output = counters["output"];
            long? total = null;
            if (input.HasValue && output.HasValue)
            {
                total = input.Value + output.Value;
                if (counters["total"].HasValue && counters["total"]!.Value != total.Value)
                    throw new DevelopmentApiException(400, "usage_mapping_mismatch", $"runs[{i}].total must equal input + output for mapping v{UsageMappingVersion}");
            }
            else if (outcome == "passed")
            {
                throw new DevelopmentApiException(400, "invalid_baseline_run", $"runs[{i}] passed run requires input and output counters");
            }
            DateTimeOffset? completedAt = null;
            if (raw.TryGetPropertyValue("completedAt", out var compNode) && compNode is not null)
            {
                if (compNode is not JsonValue cv || !cv.TryGetValue<string>(out var cs) ||
                    !DateTimeOffset.TryParse(cs, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
                    throw new DevelopmentApiException(400, "invalid_timestamp", $"runs[{i}].completedAt must be ISO-8601");
                completedAt = dt.ToUniversalTime();
            }
            var failureReason = raw.TryGetPropertyValue("failureReason", out var frNode) && frNode is not null
                ? DevelopmentRedactor.Redact(frNode.GetValue<string>(), 256)
                : null;
            runs.Add(new DevelopmentBaselineRun
            {
                RunId = runId,
                Outcome = outcome,
                RawInput = input,
                RawOutput = output,
                RawReasoning = counters["reasoning"],
                RawCacheRead = counters["cacheRead"],
                RawCacheWrite = counters["cacheWrite"],
                TotalTokens = total,
                CompletedAt = completedAt,
                FailureReason = string.IsNullOrWhiteSpace(failureReason) ? null : failureReason,
                OrderIndex = i
            });
        }
        var now = DateTimeOffset.UtcNow;
        var baseline = new DevelopmentBaseline
        {
            RouterId = (await GetSettingsAsync(ct)).RouterId,
            ProjectId = projectId,
            Label = label,
            TeacherClient = teacherClient,
            TeacherModel = teacherModel,
            Provider = provider,
            CountingConvention = convention,
            TeacherEffort = baselineTeacherEffort,
            StartingRevision = startingRevision,
            GoalFingerprint = goalFingerprint,
            Method = method,
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes,
            Synthetic = synthetic,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.DevelopmentBaselines.Add(baseline);
        foreach (var r in runs) r.BaselineId = baseline.Id;
        _db.DevelopmentBaselineRuns.AddRange(runs);
        await _db.SaveChangesAsync(ct);
        return new JsonObject { ["baseline"] = BaselineToJson(baseline, runs) };
    }

    public async Task<JsonObject> ListBaselinesAsync(string? projectId, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(projectId) && !auth.IsAdmin)
            projectId = auth.ProjectId;
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            projectId = RequireProjectId(projectId);
            if (!auth.CanAccessProject(projectId))
                throw new DevelopmentApiException(403, "project_scope_denied", "credential is not scoped to this project");
        }
        var q = _db.DevelopmentBaselines.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(projectId)) q = q.Where(b => b.ProjectId == projectId);
        var baselines = (await q.ToListAsync(ct)).OrderByDescending(b => b.CreatedAt).ToList();
        var ids = baselines.Select(b => b.Id).ToList();
        var runs = await _db.DevelopmentBaselineRuns.AsNoTracking().Where(r => ids.Contains(r.BaselineId)).ToListAsync(ct);
        var runsByBaseline = runs.GroupBy(r => r.BaselineId).ToDictionary(g => g.Key, g => g.ToList());
        var arr = new JsonArray();
        foreach (var b in baselines)
            arr.Add(BaselineToJson(b, runsByBaseline.TryGetValue(b.Id, out var list) ? list : []));
        return new JsonObject { ["baselines"] = arr, ["count"] = arr.Count };
    }

    public async Task<JsonObject> DeleteBaselineAsync(Guid id, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "baseline deletion requires local administration");
        var baseline = await _db.DevelopmentBaselines.FirstOrDefaultAsync(b => b.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "baseline_not_found", "baseline not found");
        var runs = await _db.DevelopmentBaselineRuns.Where(r => r.BaselineId == id).ToListAsync(ct);
        _db.DevelopmentBaselineRuns.RemoveRange(runs);
        _db.DevelopmentBaselines.Remove(baseline);
        await _db.SaveChangesAsync(ct);
        return new JsonObject { ["deleted"] = true, ["id"] = id, ["deletedRuns"] = runs.Count };
    }

    private JsonObject RateToJson(DevelopmentRate r) => new()
    {
        ["id"] = r.Id,
        ["provider"] = r.Provider,
        ["model"] = r.Model,
        ["currency"] = r.Currency,
        ["effectiveDate"] = r.EffectiveDate.ToUniversalTime().ToString("O"),
        ["inputPerMillion"] = r.InputPerMillion,
        ["outputPerMillion"] = r.OutputPerMillion,
        ["cacheReadPerMillion"] = r.CacheReadPerMillion,
        ["cacheWritePerMillion"] = r.CacheWritePerMillion,
        ["source"] = r.Source,
        ["createdAt"] = r.CreatedAt.ToUniversalTime().ToString("O")
    };

    public async Task<JsonObject> AddRateAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "rate edits require local administration");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "provider", "model", "currency", "effectiveDate", "inputPerMillion", "outputPerMillion",
            "cacheReadPerMillion", "cacheWritePerMillion", "source"
        };
        foreach (var kv in body)
            if (!allowed.Contains(kv.Key))
                throw new DevelopmentApiException(400, "unknown_field", $"unknown rate field '{kv.Key}'");
        var provider = ParseSafeLabel(body["provider"]?.GetValue<string>(), "provider", 64, "invalid_rate");
        var model = ParseSafeLabel(body["model"]?.GetValue<string>(), "model", 256, "invalid_rate");
        var currency = (body["currency"]?.GetValue<string>() ?? "USD").Trim().ToUpperInvariant();
        if (!Regex.IsMatch(currency, "^[A-Z]{3}$"))
            throw new DevelopmentApiException(400, "invalid_currency", "currency must be a 3-letter ISO code");
        if (body["effectiveDate"] is not JsonValue edV || !edV.TryGetValue<string>(out var edStr) ||
            !DateTimeOffset.TryParse(edStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var effectiveDate))
            throw new DevelopmentApiException(400, "invalid_effective_date", "effectiveDate must be ISO-8601");
        double ReadPrice(string key, bool required)
        {
            if (!body.TryGetPropertyValue(key, out var node) || node is null)
            {
                if (required) throw new DevelopmentApiException(400, "invalid_rate", $"{key} is required");
                return double.NaN;
            }
            if (node is not JsonValue jv)
                throw new DevelopmentApiException(400, "invalid_rate", $"{key} must be a number");
            double val;
            if (jv.TryGetValue<double>(out var d)) val = d;
            else if (jv.TryGetValue<long>(out var l)) val = l;
            else if (jv.TryGetValue<decimal>(out var dec)) val = (double)dec;
            else throw new DevelopmentApiException(400, "invalid_rate", $"{key} must be a non-negative number");
            if (double.IsNaN(val) || double.IsInfinity(val) || val < 0)
                throw new DevelopmentApiException(400, "invalid_rate", $"{key} must be a non-negative finite number");
            return val;
        }
        var input = ReadPrice("inputPerMillion", true);
        var output = ReadPrice("outputPerMillion", true);
        var cacheRead = ReadPrice("cacheReadPerMillion", false);
        var cacheWrite = ReadPrice("cacheWritePerMillion", false);
        var source = body["source"] is not null
            ? ParseSafeLabel(body["source"]?.GetValue<string>(), "source", 128, "invalid_rate", required: false)
            : "operator";
        if (string.IsNullOrWhiteSpace(source)) source = "operator";
        var rate = new DevelopmentRate
        {
            RouterId = (await GetSettingsAsync(ct)).RouterId,
            Provider = provider,
            Model = model,
            Currency = currency,
            EffectiveDate = effectiveDate.ToUniversalTime(),
            InputPerMillion = input,
            OutputPerMillion = output,
            CacheReadPerMillion = double.IsNaN(cacheRead) ? null : cacheRead,
            CacheWritePerMillion = double.IsNaN(cacheWrite) ? null : cacheWrite,
            Source = source,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.DevelopmentRates.Add(rate);
        await _db.SaveChangesAsync(ct);
        return new JsonObject { ["rate"] = RateToJson(rate) };
    }

    public async Task<JsonObject> ListRatesAsync(DevelopmentPrincipal auth, CancellationToken ct)
    {
        var rates = await _db.DevelopmentRates.AsNoTracking().ToListAsync(ct);
        rates = rates.OrderBy(r => r.Provider, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Model, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(r => r.EffectiveDate).ThenByDescending(r => r.CreatedAt).ToList();
        var arr = new JsonArray();
        foreach (var r in rates) arr.Add(RateToJson(r));
        return new JsonObject { ["rates"] = arr, ["count"] = arr.Count, ["currencyNote"] = "Rates are operator-supplied estimates; subscriptions are unsupported." };
    }

    public async Task<JsonObject> DeleteRateAsync(Guid id, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "rate deletion requires local administration");
        var rate = await _db.DevelopmentRates.FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw new DevelopmentApiException(404, "rate_not_found", "rate not found");
        _db.DevelopmentRates.Remove(rate);
        await _db.SaveChangesAsync(ct);
        return new JsonObject { ["deleted"] = true, ["id"] = id };
    }

    private static DevelopmentRate? LookupRate(IReadOnlyList<DevelopmentRate> rates, string? provider, string? model, string? currency, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model)) return null;
        return rates
            .Where(r => string.Equals(r.Provider, provider, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.Model, model, StringComparison.OrdinalIgnoreCase) &&
                        (currency is null || string.Equals(r.Currency, currency, StringComparison.OrdinalIgnoreCase)) &&
                        r.EffectiveDate <= at)
            .OrderByDescending(r => r.EffectiveDate).ThenByDescending(r => r.CreatedAt)
            .FirstOrDefault();
    }

    private static double RateCharge(DevelopmentRate rate, long input, long output, long cacheRead, long cacheWrite)
    {
        var inputPer = rate.InputPerMillion;
        var outputPer = rate.OutputPerMillion;
        var cacheReadPer = rate.CacheReadPerMillion ?? inputPer;
        var cacheWritePer = rate.CacheWritePerMillion ?? inputPer;
        var nonCached = Math.Max(0L, input - cacheRead - cacheWrite);
        var cost = (nonCached * inputPer + cacheRead * cacheReadPer + cacheWrite * cacheWritePer + output * outputPer) / 1_000_000.0;
        return Math.Round(cost, 6);
    }

    private JsonObject ComputeCostEstimate(
        JsonObject snapshot, IReadOnlyList<DevelopmentRate> rates, DateTimeOffset attributionDate)
    {
        var result = new JsonObject
        {
            ["status"] = "unavailable",
            ["estimate"] = true,
            ["notCashSavings"] = true,
            ["localOperatingCost"] = "excluded",
            ["note"] = "Estimated from operator-supplied model rates; local operating costs are excluded. Never equate token savings with money saved; subscriptions are unsupported."
        };
        var baseline = snapshot["baseline"] as JsonObject ?? new JsonObject();
        var teacher = snapshot["guidedTeacher"] as JsonObject ?? new JsonObject();
        var external = snapshot["externalStudent"] as JsonObject ?? new JsonObject();
        if (!(external["complete"]?.GetValue<bool>() ?? true))
        {
            result["reason"] = "external_usage_incomplete";
            return result;
        }
        var missing = new List<string>();
        string? currency = null;
        string? currencyMismatch = null;
        double baselineCost = 0, teacherCost = 0, externalCost = 0;
        DevelopmentRate? Find(string? provider, string? model, long input, long output, long cacheRead, long cacheWrite)
        {
            var rate = LookupRate(rates, provider, model, currency, attributionDate);
            if (rate is null)
            {
                missing.Add($"{provider ?? "unknown"}/{model ?? "unknown"}");
                return null;
            }
            if (currency is null) currency = rate.Currency;
            else if (!string.Equals(currency, rate.Currency, StringComparison.OrdinalIgnoreCase))
                currencyMismatch = $"{currency}/{rate.Currency}";
            return rate;
        }
        var baseProvider = baseline["provider"]?.GetValue<string?>();
        var baseModel = baseline["model"]?.GetValue<string?>();
        var teacherProvider = teacher["provider"]?.GetValue<string?>();
        var teacherModel = teacher["model"]?.GetValue<string?>();
        if (teacherProvider is null && !string.IsNullOrWhiteSpace(baseProvider)) teacherProvider = baseProvider;
        if (teacherModel is null && !string.IsNullOrWhiteSpace(baseModel)) teacherModel = baseModel;
        var baseRate = Find(baseProvider, baseModel,
            baseline["medianInput"]?.GetValue<long>() ?? 0,
            baseline["medianOutput"]?.GetValue<long>() ?? 0,
            baseline["medianCacheRead"]?.GetValue<long>() ?? 0,
            baseline["medianCacheWrite"]?.GetValue<long>() ?? 0);
        if (baseRate is not null)
            baselineCost = RateCharge(baseRate,
                baseline["medianInput"]?.GetValue<long>() ?? 0,
                baseline["medianOutput"]?.GetValue<long>() ?? 0,
                baseline["medianCacheRead"]?.GetValue<long>() ?? 0,
                baseline["medianCacheWrite"]?.GetValue<long>() ?? 0);
        var teacherRate = Find(teacherProvider, teacherModel,
            teacher["input"]?.GetValue<long>() ?? 0, teacher["output"]?.GetValue<long>() ?? 0,
            teacher["cacheRead"]?.GetValue<long>() ?? 0, teacher["cacheWrite"]?.GetValue<long>() ?? 0);
        if (teacherRate is not null)
            teacherCost = RateCharge(teacherRate,
                teacher["input"]?.GetValue<long>() ?? 0, teacher["output"]?.GetValue<long>() ?? 0,
                teacher["cacheRead"]?.GetValue<long>() ?? 0, teacher["cacheWrite"]?.GetValue<long>() ?? 0);
        if (external["byModel"] is JsonArray models)
        {
            foreach (var mNode in models)
            {
                if (mNode is not JsonObject m) continue;
                var eProvider = m["provider"]?.GetValue<string?>();
                var eModel = m["model"]?.GetValue<string?>();
                var eIn = m["input"]?.GetValue<long>() ?? 0;
                var eOut = m["output"]?.GetValue<long>() ?? 0;
                var eCr = m["cacheRead"]?.GetValue<long>() ?? 0;
                var eCw = m["cacheWrite"]?.GetValue<long>() ?? 0;
                var eRate = Find(eProvider, eModel, eIn, eOut, eCr, eCw);
                if (eRate is not null) externalCost += RateCharge(eRate, eIn, eOut, eCr, eCw);
            }
        }
        if (currencyMismatch is not null)
        {
            result["reason"] = "currency_mismatch";
            result["currencyMismatch"] = currencyMismatch;
            return result;
        }
        if (missing.Count > 0)
        {
            result["reason"] = "rate_missing";
            var arr = new JsonArray();
            foreach (var m in missing.Distinct().OrderBy(x => x)) arr.Add(m);
            result["missingRates"] = arr;
            return result;
        }
        if (currency is null)
        {
            result["reason"] = "rate_missing";
            return result;
        }
        result["status"] = "available";
        result["currency"] = currency;
        result["baselineCost"] = Math.Round(baselineCost, 6);
        result["guidedTeacherCost"] = Math.Round(teacherCost, 6);
        result["externalStudentCost"] = Math.Round(externalCost, 6);
        result["netCloudCostDifference"] = Math.Round(baselineCost - teacherCost - externalCost, 6);
        result["attributionDate"] = attributionDate.ToUniversalTime().ToString("O");
        return result;
    }

    // ==================== COMPARISONS / SAVINGS ====================

    private static string CanonicalGoalText(DevelopmentTask t)
    {
        var obj = new JsonObject
        {
            ["kind"] = t.Kind,
            ["objective"] = t.Objective,
            ["scope"] = DevelopmentJson.ParseNode(t.ScopeJson) ?? new JsonArray(),
            ["acceptance"] = DevelopmentJson.ParseNode(t.AcceptanceJson) ?? new JsonArray(),
            ["checks"] = DevelopmentJson.ParseNode(t.CheckIdsJson) ?? new JsonArray()
        };
        return obj.ToJsonString();
    }

    private static string ComputeSessionGoalFingerprint(IEnumerable<DevelopmentTask> tasks)
    {
        var ordered = tasks.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToList();
        if (ordered.Count == 0) return "";
        var arr = new JsonArray();
        foreach (var t in ordered)
            arr.Add(JsonNode.Parse(CanonicalGoalText(t))!);
        var text = arr.ToJsonString();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static string ComputeSessionStartingRevision(IEnumerable<DevelopmentTask> tasks)
    {
        var ordered = tasks.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id);
        var candidate = ordered.Select(t => t.BaseCommit).FirstOrDefault(b => !string.IsNullOrWhiteSpace(b));
        return (candidate ?? "").Trim();
    }

    private static bool SessionWorkCompleted(List<DevelopmentTask> tasks, DevelopmentSession session, out string qualityOutcome)
    {
        if (tasks.Count == 0)
        {
            qualityOutcome = "unknown";
            return false;
        }
        if (session.State != "closed")
        {
            qualityOutcome = tasks.Any(t => t.State is "failed" or "blocked" or "cancelled" or "conflict") ? "failed" : "incomplete";
            return false;
        }
        if (tasks.Any(t => t.State == "failed" || t.State == "blocked" || t.State == "cancelled" || t.State == "conflict"))
        {
            qualityOutcome = "failed";
            return false;
        }
        if (tasks.Any(t => t.State != "completed"))
        {
            qualityOutcome = "incomplete";
            return false;
        }
        qualityOutcome = "passed";
        return true;
    }

    private JsonObject BuildExternalStudentSummary(IEnumerable<DevelopmentUsageRecord> records, bool syntheticFlag)
    {
        var list = records.Where(r => !r.Synthetic == !syntheticFlag && r.TargetKind == "external").ToList();
        long input = 0, output = 0, reasoning = 0, cacheRead = 0, cacheWrite = 0, total = 0;
        int attempts = 0, measured = 0, partial = 0, missing = 0, malformed = 0, unavailable = 0, legacy = 0;
        long partialTokens = 0;
        bool complete = true;
        var byModel = new Dictionary<string, (string Provider, string Model, long Input, long Output, long Reasoning, long CacheRead, long CacheWrite, long Total, int Attempts)>(StringComparer.Ordinal);
        foreach (var r in list)
        {
            attempts++;
            if (r.UsageStatus == "measured")
            {
                measured++;
                input += r.RawInput ?? 0;
                output += r.RawOutput ?? 0;
                reasoning += r.RawReasoning ?? 0;
                cacheRead += r.RawCacheRead ?? 0;
                cacheWrite += r.RawCacheWrite ?? 0;
                total += r.TotalTokens ?? 0;
                var key = $"{r.Provider ?? ""}/{r.Model ?? ""}";
                var cur = byModel.TryGetValue(key, out var b) ? b : (r.Provider ?? "", r.Model ?? "", 0, 0, 0, 0, 0, 0, 0);
                byModel[key] = (cur.Item1, cur.Item2, cur.Item3 + (r.RawInput ?? 0), cur.Item4 + (r.RawOutput ?? 0),
                    cur.Item5 + (r.RawReasoning ?? 0), cur.Item6 + (r.RawCacheRead ?? 0), cur.Item7 + (r.RawCacheWrite ?? 0),
                    cur.Item8 + (r.TotalTokens ?? 0), cur.Item9 + 1);
            }
            else
            {
                complete = false;
                switch (r.UsageStatus)
                {
                    case "partial": partial++; partialTokens += r.TotalTokens ?? 0; break;
                    case "malformed": malformed++; break;
                    case "unavailable": unavailable++; break;
                    default: missing++; break;
                }
                if (r.LegacyPartial) legacy++;
            }
        }
        var modelArr = new JsonArray();
        foreach (var kv in byModel.OrderBy(k => k.Key))
        {
            var v = kv.Value;
            modelArr.Add(new JsonObject
            {
                ["provider"] = v.Provider,
                ["model"] = v.Model,
                ["input"] = v.Input,
                ["output"] = v.Output,
                ["reasoning"] = v.Reasoning,
                ["cacheRead"] = v.CacheRead,
                ["cacheWrite"] = v.CacheWrite,
                ["total"] = v.Total,
                ["attempts"] = v.Attempts
            });
        }
        return new JsonObject
        {
            ["attempts"] = attempts,
            ["measuredAttempts"] = measured,
            ["input"] = input,
            ["output"] = output,
            ["reasoning"] = reasoning,
            ["cacheRead"] = cacheRead,
            ["cacheWrite"] = cacheWrite,
            ["total"] = total,
            ["complete"] = complete,
            ["status"] = new JsonObject
            {
                ["measured"] = measured,
                ["partial"] = partial,
                ["missing"] = missing,
                ["malformed"] = malformed,
                ["unavailable"] = unavailable,
                ["legacyPartial"] = legacy,
                ["partialTokens"] = partialTokens
            },
            ["byModel"] = modelArr
        };
    }

    private JsonObject BuildTeacherSummaryForSession(
        List<DevelopmentTeacherUsage> rows, bool syntheticFlag)
    {
        // rows already filtered to the relevant synthetic flag set by caller
        var eval = EvaluateTeacherRows(rows);
        var obj = new JsonObject
        {
            ["available"] = eval.Available,
            ["complete"] = eval.Complete,
            ["completeness"] = eval.Completeness,
            ["reason"] = eval.Reason,
            ["teacherClient"] = eval.TeacherClient,
            ["teacherModel"] = eval.TeacherModel,
            ["provider"] = eval.Provider,
            ["input"] = eval.Input,
            ["output"] = eval.Output,
            ["reasoning"] = eval.Reasoning,
            ["cacheRead"] = eval.CacheRead,
            ["cacheWrite"] = eval.CacheWrite,
            ["total"] = eval.Total,
            ["userReported"] = eval.UserReported,
            ["mappingVersion"] = UsageMappingVersion,
            ["mappingVersionOk"] = eval.MappingVersionOk,
            ["sources"] = DevelopmentJson.StringArray(eval.Sources),
            ["sourceLabel"] = TeacherSourceLabel(eval),
            ["bridge"] = eval.Bridge,
            ["missingCounters"] = eval.MissingCounters,
            ["partialCountersIncluded"] = true,
            ["effectiveRecordIds"] = new JsonArray(eval.EffectiveIds.Select(id => (JsonNode?)JsonValue.Create(id.ToString())).ToArray()),
            ["effectiveCount"] = eval.EffectiveCount,
            ["attribution"] = eval.Attribution
        };
        return obj;
    }

    /// <summary>
    /// Derive historical guided teacher effort only from immutable task policy snapshots captured
    /// at task registration. Missing snapshots are unknown (never guessed as standard), and
    /// sessions containing both standard and economy tasks are attributed as mixed.
    /// </summary>
    private static (string Effort, JsonObject Coverage) DeriveHistoricalTeacherEffort(IEnumerable<DevelopmentTask> tasks)
    {
        int total = 0, standard = 0, economy = 0, unknown = 0;
        foreach (var task in tasks)
        {
            total++;
            string? effort = null;
            try
            {
                var snap = DevelopmentJson.ParseObject(task.PolicySnapshotJson);
                if (snap["teacherEffort"] is JsonValue tev && tev.TryGetValue<string>(out var raw) && !string.IsNullOrWhiteSpace(raw))
                    effort = raw.Trim().ToLowerInvariant();
            }
            catch
            {
                effort = null;
            }
            if (effort == "standard") standard++;
            else if (effort == "economy") economy++;
            else unknown++;
        }
        bool mixed = standard > 0 && economy > 0;
        string resolved = mixed ? "mixed"
            : unknown > 0 ? "unknown"
            : standard > 0 ? "standard"
            : economy > 0 ? "economy"
            : "unknown";
        var coverage = new JsonObject
        {
            ["tasks"] = total,
            ["standard"] = standard,
            ["economy"] = economy,
            ["unknown"] = unknown,
            ["complete"] = total > 0 && unknown == 0,
            ["mixed"] = mixed,
            ["source"] = "task_policy_snapshots"
        };
        return (resolved, coverage);
    }

    public async Task<JsonObject> CompareSavingsAsync(JsonObject body, DevelopmentPrincipal auth, CancellationToken ct)
    {
        if (!auth.IsAdmin)
            throw new DevelopmentApiException(403, "admin_required", "savings comparison requires local administration");
        var projectId = RequireProjectId(body["projectId"]?.GetValue<string>());
        if (body["sessionId"] is not JsonValue sidV || !sidV.TryGetValue<string>(out var sidStr) || !Guid.TryParse(sidStr, out var sessionId))
            throw new DevelopmentApiException(400, "session_required", "sessionId must be a UUID");
        if (body["baselineId"] is not JsonValue bidV || !bidV.TryGetValue<string>(out var bidStr) || !Guid.TryParse(bidStr, out var baselineId))
            throw new DevelopmentApiException(400, "baseline_required", "baselineId must be a UUID");
        var session = await _db.DevelopmentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (session.ProjectId != projectId)
            throw new DevelopmentApiException(403, "session_project_mismatch", "session does not belong to this project");
        var baseline = await _db.DevelopmentBaselines.AsNoTracking().FirstOrDefaultAsync(b => b.Id == baselineId, ct)
            ?? throw new DevelopmentApiException(404, "baseline_not_found", "baseline not found");
        if (baseline.ProjectId != projectId)
            throw new DevelopmentApiException(403, "baseline_project_mismatch", "baseline does not belong to this project");
        var runs = await _db.DevelopmentBaselineRuns.AsNoTracking().Where(r => r.BaselineId == baselineId).OrderBy(r => r.OrderIndex).ToListAsync(ct);
        var tasks = await _db.DevelopmentTasks.AsNoTracking().Where(t => t.SessionId == sessionId).ToListAsync(ct);
        var tasksOrdered = tasks.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToList();
        var teacherRows = await _db.DevelopmentTeacherUsage.AsNoTracking().Where(r => r.SessionId == sessionId).ToListAsync(ct);
        var teacherForFlag = teacherRows.Where(r => r.Synthetic == baseline.Synthetic).ToList();
        var eval = EvaluateTeacherRows(teacherForFlag);
        var stats = ComputeBaselineStats(runs);
        var usageRecords = await _db.DevelopmentUsageRecords.AsNoTracking().Where(r => r.SessionId == sessionId).ToListAsync(ct);
        var externalSummary = BuildExternalStudentSummary(usageRecords, baseline.Synthetic);
        var attDate = (session.ClosedAt ?? session.CreatedAt).ToUniversalTime();
        var (sessionEffort, sessionEffortCoverage) = DeriveHistoricalTeacherEffort(tasksOrdered);
        var sessionStarting = ComputeSessionStartingRevision(tasksOrdered);
        var sessionGoal = ComputeSessionGoalFingerprint(tasksOrdered);
        bool workCompleted = SessionWorkCompleted(tasksOrdered, session, out var qualityOutcome);

        string? reason = null;
        if (!workCompleted) reason = "session_not_completed";
        else if (!eval.Available) reason = "teacher_usage_missing";
        else if (eval.Mixed) reason = "teacher_usage_mixed";
        else if (!eval.Complete) reason = "teacher_usage_incomplete";
        else if (!string.Equals(eval.TeacherClient, baseline.TeacherClient, StringComparison.OrdinalIgnoreCase)) reason = "teacher_client_mismatch";
        else if (!string.Equals(eval.TeacherModel, baseline.TeacherModel, StringComparison.OrdinalIgnoreCase)) reason = "teacher_model_mismatch";
        else if (!string.IsNullOrWhiteSpace(baseline.Provider) && !string.IsNullOrWhiteSpace(eval.Provider) &&
                 !string.Equals(eval.Provider, baseline.Provider, StringComparison.OrdinalIgnoreCase)) reason = "teacher_provider_mismatch";
        else if (!eval.MappingVersionOk || !string.Equals(baseline.CountingConvention, UsageMappingName, StringComparison.Ordinal)) reason = "counting_convention_mismatch";
        else if (string.IsNullOrEmpty(sessionStarting)) reason = "starting_revision_unknown";
        else if (!string.Equals(sessionStarting, baseline.StartingRevision, StringComparison.Ordinal)) reason = "starting_revision_mismatch";
        else if (string.IsNullOrEmpty(sessionGoal)) reason = "goal_unknown";
        else if (!string.Equals(sessionGoal, baseline.GoalFingerprint, StringComparison.Ordinal)) reason = "goal_mismatch";
        else if (stats.SuccessfulRuns == 0 || !stats.MedianTotal.HasValue) reason = "baseline_no_successful_runs";
        else if (stats.MedianTotal.Value == 0) reason = "zero_baseline";

        var status = reason is null ? "matched" : "unavailable";
        long? baselineTokens = stats.MedianTotal;
        long? guidedTokens = eval.Available ? eval.Total : null;
        long? savings = status == "matched" ? baselineTokens - guidedTokens : null;
        double? percent = status == "matched" && baselineTokens is > 0
            ? Math.Round(100.0 * (baselineTokens!.Value - guidedTokens!.Value) / baselineTokens.Value, 4)
            : null;

        var snapshot = new JsonObject
        {
            ["version"] = 1,
            ["comparisonVersion"] = 1,
            ["projectId"] = projectId,
            ["sessionId"] = sessionId,
            ["baselineId"] = baseline.Id,
            ["synthetic"] = baseline.Synthetic,
            ["method"] = baseline.Method,
            ["countingConvention"] = baseline.CountingConvention,
            ["teacherClient"] = baseline.TeacherClient,
            ["teacherModel"] = baseline.TeacherModel,
            ["provider"] = baseline.Provider,
            ["teacherEffort"] = sessionEffort,
            ["teacherEffortCoverage"] = sessionEffortCoverage,
            ["baselineTeacherEffort"] = baseline.TeacherEffort,
            ["startingRevision"] = baseline.StartingRevision,
            ["sessionStartingRevision"] = sessionStarting,
            ["goalFingerprint"] = baseline.GoalFingerprint,
            ["sessionGoalFingerprint"] = sessionGoal,
            ["sessionCompletionDate"] = (session.ClosedAt ?? session.CreatedAt).ToUniversalTime().ToString("O"),
            ["baseline"] = new JsonObject
            {
                ["provider"] = baseline.Provider,
                ["model"] = baseline.TeacherModel,
                ["medianTotal"] = stats.MedianTotal,
                ["medianInput"] = stats.MedianInput,
                ["medianOutput"] = stats.MedianOutput,
                ["medianCacheRead"] = stats.MedianCacheRead,
                ["medianCacheWrite"] = stats.MedianCacheWrite,
                ["successfulRuns"] = stats.SuccessfulRuns,
                ["failedRuns"] = stats.FailedRuns,
                ["incompleteRuns"] = stats.IncompleteRuns,
                ["failedTokens"] = stats.FailedTokens,
                ["successfulRunIds"] = DevelopmentJson.StringArray(stats.SuccessfulRunIds)
            },
            ["guidedTeacher"] = BuildTeacherSummaryForSession(teacherForFlag, baseline.Synthetic),
            ["externalStudent"] = externalSummary,
            ["qualityOutcome"] = qualityOutcome,
            ["status"] = status,
            ["reason"] = reason,
            ["savings"] = status == "matched" ? new JsonObject
            {
                ["baselineTeacherTokens"] = baselineTokens,
                ["guidedTeacherTokens"] = guidedTokens,
                ["estimatedTeacherSavings"] = savings,
                ["savingsPercent"] = percent,
                ["formula"] = "B - G; percent = 100 * (B - G) / B; negative savings preserved"
            } : null,
            ["computedAt"] = DateTimeOffset.UtcNow.ToString("O")
        };
        var rates = await _db.DevelopmentRates.AsNoTracking().ToListAsync(ct);
        snapshot["cost"] = ComputeCostEstimate(snapshot, rates, attDate);

        var routerId = (await GetSettingsAsync(ct)).RouterId;
        var dedup = $"cmp1:{routerId}:{projectId}:{sessionId:N}:{baselineId:N}";
        await TaskGate.WaitAsync(ct);
        try
        {
            var existing = await _db.DevelopmentSavingsComparisons.FirstOrDefaultAsync(c => c.DedupKey == dedup, ct);
            var now = DateTimeOffset.UtcNow;
            bool created;
            DevelopmentSavingsComparison comparison;
            if (existing is null)
            {
                comparison = new DevelopmentSavingsComparison
                {
                    RouterId = routerId,
                    DedupKey = dedup,
                    ProjectId = projectId,
                    SessionId = sessionId,
                    BaselineId = baselineId,
                    CreatedAt = now
                };
                _db.DevelopmentSavingsComparisons.Add(comparison);
                created = true;
            }
            else
            {
                comparison = existing;
                created = false;
            }
            comparison.Status = status;
            comparison.Reason = reason;
            comparison.BaselineTokens = baselineTokens;
            comparison.GuidedTeacherTokens = guidedTokens;
            comparison.TeacherSavings = savings;
            comparison.SavingsPercent = percent;
            comparison.QualityOutcome = qualityOutcome;
            comparison.BaselineRunIdsJson = DevelopmentJson.Serialize(snapshot["baseline"]?["successfulRunIds"] ?? new JsonArray());
            var teacherIdArray = new JsonArray();
            foreach (var tid in eval.EffectiveIds) teacherIdArray.Add(tid.ToString());
            comparison.TeacherUsageIdsJson = DevelopmentJson.Serialize(teacherIdArray);
            comparison.SnapshotJson = snapshot.ToJsonString();
            comparison.CompletedAt = now;
            await _db.SaveChangesAsync(ct);
            return new JsonObject
            {
                ["comparison"] = ComparisonToJson(comparison),
                ["created"] = created,
                ["status"] = status,
                ["reason"] = reason,
                ["savings"] = snapshot["savings"]?.DeepClone(),
                ["cost"] = snapshot["cost"]?.DeepClone(),
                ["coverage"] = new JsonObject
                {
                    ["formula"] = "Estimated teacher token savings = B - G; percentage = 100 * (B - G) / B for B > 0; negative preserved."
                }
            };
        }
        finally
        {
            TaskGate.Release();
        }
    }

    private static bool IsSyntheticComparison(DevelopmentSavingsComparison c, IReadOnlyDictionary<Guid, DevelopmentBaseline> baselines)
    {
        if (baselines.TryGetValue(c.BaselineId, out var b) && b.Synthetic) return true;
        try
        {
            var snap = JsonNode.Parse(c.SnapshotJson) as JsonObject;
            if (snap?["synthetic"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s) return true;
        }
        catch { }
        return false;
    }

    private JsonObject ComparisonToJson(DevelopmentSavingsComparison c)
    {
        var snap = DevelopmentJson.ParseObject(c.SnapshotJson);
        var costNode = snap["cost"]?.DeepClone();
        var snapshotOut = (JsonObject)snap.DeepClone();
        return new JsonObject
        {
            ["id"] = c.Id,
            ["projectId"] = c.ProjectId,
            ["sessionId"] = c.SessionId,
            ["baselineId"] = c.BaselineId,
            ["status"] = c.Status,
            ["available"] = c.Status == "matched",
            ["reason"] = c.Reason,
            ["baselineTokens"] = c.BaselineTokens,
            ["guidedTeacherTokens"] = c.GuidedTeacherTokens,
            ["estimatedTeacherSavings"] = c.TeacherSavings,
            ["savingsPercent"] = c.SavingsPercent,
            ["qualityOutcome"] = c.QualityOutcome,
            ["teacherEffort"] = snap["teacherEffort"]?.GetValue<string>() ?? "unknown",
            ["teacherEffortCoverage"] = snap["teacherEffortCoverage"]?.DeepClone(),
            ["baselineTeacherEffort"] = snap["baselineTeacherEffort"]?.GetValue<string>(),
            ["synthetic"] = snap["synthetic"]?.GetValue<bool>() ?? false,
            ["sessionCompletionDate"] = snap["sessionCompletionDate"]?.DeepClone(),
            ["createdAt"] = c.CreatedAt.ToUniversalTime().ToString("O"),
            ["completedAt"] = c.CompletedAt?.ToUniversalTime().ToString("O"),
            ["snapshot"] = snapshotOut,
            ["cost"] = costNode
        };
    }

    // ==================== AGGREGATION / SUMMARY ====================

    private sealed class UsageTotals
    {
        public int Attempts;
        public int Measured;
        public long Input, Output, Reasoning, CacheRead, CacheWrite, Total;
        public Dictionary<string, long[]> ByRole = new(StringComparer.Ordinal);
        public Dictionary<string, long[]> ByModel = new(StringComparer.Ordinal);
        public void Add(DevelopmentUsageRecord r)
        {
            Attempts++;
            if (r.UsageStatus != "measured") return;
            Measured++;
            var inp = r.RawInput ?? 0; var outp = r.RawOutput ?? 0;
            Input += inp; Output += outp; Reasoning += r.RawReasoning ?? 0;
            CacheRead += r.RawCacheRead ?? 0; CacheWrite += r.RawCacheWrite ?? 0;
            Total += r.TotalTokens ?? 0;
            var role = string.IsNullOrWhiteSpace(r.AttemptRole) ? "implementation" : r.AttemptRole;
            var rb = ByRole.TryGetValue(role, out var cur) ? cur : new long[7];
            rb[0]++; rb[1] += inp; rb[2] += outp; rb[3] += r.RawReasoning ?? 0; rb[4] += r.RawCacheRead ?? 0; rb[5] += r.RawCacheWrite ?? 0; rb[6] += r.TotalTokens ?? 0;
            ByRole[role] = rb;
            var modelKey = $"{r.Provider ?? ""}/{r.Model ?? ""}";
            var mb = ByModel.TryGetValue(modelKey, out var mcur) ? mcur : new long[7];
            mb[0]++; mb[1] += inp; mb[2] += outp; mb[3] += r.RawReasoning ?? 0; mb[4] += r.RawCacheRead ?? 0; mb[5] += r.RawCacheWrite ?? 0; mb[6] += r.TotalTokens ?? 0;
            ByModel[modelKey] = mb;
        }
        public JsonObject ToJson(string? roleLabel = null)
        {
            var roles = new JsonObject();
            foreach (var kv in ByRole.OrderBy(k => k.Key))
                roles[kv.Key] = new JsonObject
                {
                    ["attempts"] = kv.Value[0], ["input"] = kv.Value[1], ["output"] = kv.Value[2],
                    ["reasoning"] = kv.Value[3], ["cacheRead"] = kv.Value[4], ["cacheWrite"] = kv.Value[5], ["total"] = kv.Value[6]
                };
            var models = new JsonArray();
            foreach (var kv in ByModel.OrderBy(k => k.Key))
            {
                var parts = kv.Key.Split('/', 2);
                models.Add(new JsonObject
                {
                    ["provider"] = parts.Length > 1 ? parts[0] : "",
                    ["model"] = parts.Length > 1 ? parts[1] : kv.Key,
                    ["attempts"] = kv.Value[0], ["input"] = kv.Value[1], ["output"] = kv.Value[2],
                    ["reasoning"] = kv.Value[3], ["cacheRead"] = kv.Value[4], ["cacheWrite"] = kv.Value[5], ["total"] = kv.Value[6]
                });
            }
            var obj = new JsonObject
            {
                ["attempts"] = Attempts,
                ["measuredAttempts"] = Measured,
                ["input"] = Input,
                ["output"] = Output,
                ["reasoning"] = Reasoning,
                ["cacheRead"] = CacheRead,
                ["cacheWrite"] = CacheWrite,
                ["total"] = Total,
                ["byRole"] = roles,
                ["byModel"] = models
            };
            if (roleLabel is not null) obj["role"] = roleLabel;
            return obj;
        }
    }

    private static JsonObject UnverifiedToJson(IEnumerable<DevelopmentUsageRecord> records)
    {
        int partial = 0, missing = 0, malformed = 0, unavailable = 0, legacy = 0;
        long legacyTokens = 0, partialTokens = 0;
        foreach (var r in records)
        {
            if (r.UsageStatus == "measured") continue;
            switch (r.UsageStatus)
            {
                case "partial": partial++; partialTokens += r.TotalTokens ?? 0; break;
                case "malformed": malformed++; break;
                case "unavailable": unavailable++; break;
                default: missing++; break;
            }
            if (r.LegacyPartial) { legacy++; legacyTokens += r.TotalTokens ?? 0; }
        }
        return new JsonObject
        {
            ["partial"] = partial,
            ["missing"] = missing,
            ["malformed"] = malformed,
            ["unavailable"] = unavailable,
            ["legacyPartial"] = legacy,
            ["legacyPartialTokens"] = legacyTokens,
            ["partialTokens"] = partialTokens
        };
    }

    private JsonObject BuildTeacherTotals(
        UsageContext ctx, List<DevelopmentTeacherUsage> rows, List<Guid> sessionsInScope, out List<(Guid SessionId, TeacherUsageEval Eval)> evals)
    {
        evals = [];
        var bySession = rows.GroupBy(r => r.SessionId).ToDictionary(g => g.Key, g => g.ToList());
        long input = 0, output = 0, reasoning = 0, cacheRead = 0, cacheWrite = 0, total = 0;
        int withUsage = 0, missing = 0, incomplete = 0, bridgeSessions = 0, manualSessions = 0, missingCounterSessions = 0;
        long bridgeInput = 0, bridgeOutput = 0, bridgeTotal = 0, manualInput = 0, manualOutput = 0, manualTotal = 0;
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var byModel = new Dictionary<string, long[]>(StringComparer.Ordinal);
        bool anyUserReported = false;
        foreach (var sid in sessionsInScope)
        {
            var sRows = bySession.TryGetValue(sid, out var list) ? list : [];
            var eval = EvaluateTeacherRows(sRows);
            evals.Add((sid, eval));
            if (!eval.Available) { missing++; continue; }
            withUsage++;
            if (!eval.Complete) incomplete++;
            if (eval.MissingCounters) missingCounterSessions++;
            if (eval.Bridge)
            {
                bridgeSessions++;
                bridgeInput += eval.Input; bridgeOutput += eval.Output; bridgeTotal += eval.Total;
            }
            else
            {
                manualSessions++;
                manualInput += eval.Input; manualOutput += eval.Output; manualTotal += eval.Total;
            }
            if (eval.UserReported) anyUserReported = true;
            foreach (var s in eval.Sources) sources.Add(s);
            input += eval.Input; output += eval.Output; reasoning += eval.Reasoning;
            cacheRead += eval.CacheRead; cacheWrite += eval.CacheWrite; total += eval.Total;
            if (!string.IsNullOrWhiteSpace(eval.TeacherModel))
            {
                var key = $"{eval.Provider ?? ""}/{eval.TeacherModel}";
                var cur = byModel.TryGetValue(key, out var arr) ? arr : new long[8];
                cur[0]++; cur[1] += eval.Input; cur[2] += eval.Output; cur[3] += eval.Reasoning;
                cur[4] += eval.CacheRead; cur[5] += eval.CacheWrite; cur[6] += eval.Total; cur[7] += eval.Complete ? 1 : 0;
                byModel[key] = cur;
            }
        }
        var modelArr = new JsonArray();
        foreach (var kv in byModel.OrderBy(k => k.Key))
        {
            var parts = kv.Key.Split('/', 2);
            modelArr.Add(new JsonObject
            {
                ["provider"] = parts.Length > 1 ? parts[0] : "",
                ["model"] = parts.Length > 1 ? parts[1] : kv.Key,
                ["sessions"] = kv.Value[0], ["input"] = kv.Value[1], ["output"] = kv.Value[2],
                ["reasoning"] = kv.Value[3], ["cacheRead"] = kv.Value[4], ["cacheWrite"] = kv.Value[5],
                ["total"] = kv.Value[6], ["completeSessions"] = kv.Value[7]
            });
        }
        return new JsonObject
        {
            ["sessionsWithUsage"] = withUsage,
            ["sessionsMissing"] = missing,
            ["incompleteSessions"] = incomplete,
            ["missingCounterSessions"] = missingCounterSessions,
            ["bridgeSessions"] = bridgeSessions,
            ["manualSessions"] = manualSessions,
            ["bridge"] = new JsonObject
            {
                ["sessions"] = bridgeSessions,
                ["input"] = bridgeInput,
                ["output"] = bridgeOutput,
                ["total"] = bridgeTotal,
                ["label"] = "bridge (guided tool boundary counters)",
                ["partialCountersIncluded"] = true,
                ["completeSavingsEligible"] = false
            },
            ["manual"] = new JsonObject
            {
                ["sessions"] = manualSessions,
                ["input"] = manualInput,
                ["output"] = manualOutput,
                ["total"] = manualTotal,
                ["label"] = "manual / imported"
            },
            ["partialCountersIncluded"] = true,
            ["coverage"] = new JsonObject
            {
                ["sessionsInScope"] = sessionsInScope.Count,
                ["sessionsWithUsage"] = withUsage,
                ["sessionsMissing"] = missing,
                ["incompleteSessions"] = incomplete,
                ["missingCounterSessions"] = missingCounterSessions
            },
            ["userReported"] = true,
            ["anyUserReported"] = anyUserReported,
            ["label"] = "user-reported",
            ["complete"] = incomplete == 0 && withUsage > 0,
            ["input"] = input,
            ["output"] = output,
            ["reasoning"] = reasoning,
            ["cacheRead"] = cacheRead,
            ["cacheWrite"] = cacheWrite,
            ["total"] = total,
            ["sources"] = DevelopmentJson.StringArray(sources.OrderBy(x => x)),
            ["byModel"] = modelArr
        };
    }

    private JsonObject BuildSavingsBlock(
        UsageContext ctx, List<Guid> sessionsInScope, List<(Guid SessionId, TeacherUsageEval Eval)> teacherEvals)
    {
        var teacherEvalMap = teacherEvals.ToDictionary(x => x.SessionId, x => x.Eval);
        var realMatched = new Dictionary<Guid, DevelopmentSavingsComparison>();
        var latestBySession = ctx.Comparisons
            .GroupBy(c => c.SessionId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(c => c.CompletedAt ?? c.CreatedAt).First());
        foreach (var c in ctx.Comparisons.Where(c => c.Status == "matched" && !IsSyntheticComparison(c, ctx.Baselines)))
        {
            if (!sessionsInScope.Contains(c.SessionId)) continue;
            if (!realMatched.TryGetValue(c.SessionId, out var existing) ||
                (c.CompletedAt ?? c.CreatedAt) > (existing.CompletedAt ?? existing.CreatedAt))
                realMatched[c.SessionId] = c;
        }
        var matched = realMatched.Values.OrderBy(c => c.CompletedAt ?? c.CreatedAt).ToList();
        int totalSessions = sessionsInScope.Count;
        int matchedCount = matched.Count;
        long sumB = matched.Sum(c => c.BaselineTokens ?? 0);
        long sumG = matched.Sum(c => c.GuidedTeacherTokens ?? 0);
        long? sumSavings = matchedCount > 0 ? sumB - sumG : null;
        double? percent = matchedCount > 0 && sumB > 0 ? Math.Round(100.0 * (sumB - sumG) / sumB, 4) : null;
        var reasonCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var sid in sessionsInScope)
        {
            if (realMatched.ContainsKey(sid)) continue;
            var reason = "no_baseline_linked";
            if (latestBySession.TryGetValue(sid, out var cmp) && cmp.Status != "matched")
                reason = cmp.Reason ?? "unavailable";
            reasonCounts[reason] = reasonCounts.TryGetValue(reason, out var n) ? n + 1 : 1;
        }
        var reasonsObj = new JsonObject();
        foreach (var kv in reasonCounts.OrderBy(k => k.Key)) reasonsObj[kv.Key] = kv.Value;

        // External student tokens for matched sessions (live from durable records; excludes synthetic).
        long externalMatchedTotal = 0;
        bool externalComplete = true;
        var externalByModel = new Dictionary<string, long[]>(StringComparer.Ordinal);
        var matchedIds = realMatched.Keys.ToHashSet();
        foreach (var g in ctx.RealRecords.Where(r => r.SessionId.HasValue && matchedIds.Contains(r.SessionId.Value) && r.TargetKind == "external").GroupBy(r => r.SessionId!.Value))
        {
            foreach (var r in g)
            {
                if (r.UsageStatus != "measured") { externalComplete = false; continue; }
                var inp = r.RawInput ?? 0; var outp = r.RawOutput ?? 0;
                externalMatchedTotal += r.TotalTokens ?? 0;
                var key = $"{r.Provider ?? ""}/{r.Model ?? ""}";
                var cur = externalByModel.TryGetValue(key, out var arr) ? arr : new long[6];
                cur[0]++; cur[1] += inp; cur[2] += outp; cur[3] += r.RawCacheRead ?? 0; cur[4] += r.RawCacheWrite ?? 0; cur[5] += r.TotalTokens ?? 0;
                externalByModel[key] = cur;
            }
        }
        long? totalCloudGuided = matchedCount > 0 && externalComplete ? sumG + externalMatchedTotal : null;
        long? netCloudDiff = matchedCount > 0 && externalComplete ? sumB - (sumG + externalMatchedTotal) : null;

        // Aggregate cost across matched comparisons using current operator rates.
        var costs = new List<JsonObject>();
        foreach (var c in matched)
        {
            var snap = DevelopmentJson.ParseObject(c.SnapshotJson);
            var attDate = DateTimeOffset.TryParse(snap["sessionCompletionDate"]?.GetValue<string>(), out var dt) ? dt.ToUniversalTime() : DateTimeOffset.UtcNow;
            costs.Add(ComputeCostEstimate(snap, ctx.Rates, attDate));
        }
        var costObj = new JsonObject
        {
            ["status"] = "unavailable",
            ["estimate"] = true,
            ["notCashSavings"] = true,
            ["localOperatingCost"] = "excluded",
            ["note"] = "Estimated from operator-supplied model rates; local operating costs are excluded. Never equate token savings with money saved."
        };
        if (matchedCount == 0)
        {
            costObj["reason"] = "no_comparable_sessions";
        }
        else if (costs.Any(c => (c["status"]?.GetValue<string>() ?? "") != "available"))
        {
            var first = costs.First(c => (c["status"]?.GetValue<string>() ?? "") != "available");
            costObj["reason"] = first["reason"]?.GetValue<string>() ?? "rate_missing";
            if (first["missingRates"] is JsonArray mr) costObj["missingRates"] = mr.DeepClone();
        }
        else
        {
            var currencies = costs.Select(c => c["currency"]?.GetValue<string>() ?? "USD").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (currencies.Count > 1)
            {
                costObj["reason"] = "currency_mismatch";
            }
            else
            {
                double bc = costs.Sum(c => c["baselineCost"]?.GetValue<double>() ?? 0);
                double tc = costs.Sum(c => c["guidedTeacherCost"]?.GetValue<double>() ?? 0);
                double ec = costs.Sum(c => c["externalStudentCost"]?.GetValue<double>() ?? 0);
                costObj["status"] = "available";
                costObj["currency"] = currencies[0];
                costObj["baselineCost"] = Math.Round(bc, 6);
                costObj["guidedTeacherCost"] = Math.Round(tc, 6);
                costObj["externalStudentCost"] = Math.Round(ec, 6);
                costObj["netCloudCostDifference"] = Math.Round(bc - tc - ec, 6);
            }
        }

        var externalModels = new JsonArray();
        foreach (var kv in externalByModel.OrderBy(k => k.Key))
        {
            var parts = kv.Key.Split('/', 2);
            externalModels.Add(new JsonObject
            {
                ["provider"] = parts.Length > 1 ? parts[0] : "",
                ["model"] = parts.Length > 1 ? parts[1] : kv.Key,
                ["attempts"] = kv.Value[0], ["input"] = kv.Value[1], ["output"] = kv.Value[2],
                ["cacheRead"] = kv.Value[3], ["cacheWrite"] = kv.Value[4], ["total"] = kv.Value[5]
            });
        }
        var effortGroups = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var effortKeys = new[] { "standard", "economy", "mixed", "unknown" };
        foreach (var c in matched)
        {
            var snap = DevelopmentJson.ParseObject(c.SnapshotJson);
            var rawEffort = snap["teacherEffort"]?.GetValue<string>() ?? "unknown";
            var effort = effortKeys.Contains(rawEffort) ? rawEffort : "unknown";
            if (!effortGroups.TryGetValue(effort, out var grp))
            {
                grp = new JsonObject
                {
                    ["sessions"] = 0L,
                    ["baselineTeacherTokens"] = 0L,
                    ["guidedTeacherTokens"] = 0L
                };
                effortGroups[effort] = grp;
            }
            grp["sessions"] = (grp["sessions"]?.GetValue<long>() ?? 0) + 1;
            grp["baselineTeacherTokens"] = (grp["baselineTeacherTokens"]?.GetValue<long>() ?? 0) + (c.BaselineTokens ?? 0);
            grp["guidedTeacherTokens"] = (grp["guidedTeacherTokens"]?.GetValue<long>() ?? 0) + (c.GuidedTeacherTokens ?? 0);
        }
        var effortArr = new JsonArray();
        foreach (var effort in effortKeys)
        {
            if (!effortGroups.TryGetValue(effort, out var grp))
            {
                effortArr.Add(new JsonObject { ["teacherEffort"] = effort, ["sessions"] = 0, ["baselineTeacherTokens"] = null, ["guidedTeacherTokens"] = null, ["estimatedTeacherSavings"] = null, ["savingsPercent"] = null });
                continue;
            }
            var b = grp["baselineTeacherTokens"]?.GetValue<long>() ?? 0;
            var g = grp["guidedTeacherTokens"]?.GetValue<long>() ?? 0;
            effortArr.Add(new JsonObject
            {
                ["teacherEffort"] = effort,
                ["sessions"] = grp["sessions"]?.GetValue<long>() ?? 0,
                ["baselineTeacherTokens"] = b,
                ["guidedTeacherTokens"] = g,
                ["estimatedTeacherSavings"] = b - g,
                ["savingsPercent"] = b > 0 ? Math.Round(100.0 * (b - g) / b, 4) : null
            });
        }
        return new JsonObject
        {
            ["comparableSessions"] = matchedCount,
            ["totalSessions"] = totalSessions,
            ["byTeacherEffort"] = effortArr,
            ["teacherEffortAttribution"] = "Derived from immutable task policy snapshots captured at task registration; mixed-effort and unknown sessions are reported separately and never guessed as standard.",
            ["comparisonKindNote"] = "Baselines are teacher-only runs; teacherEffort describes the guided session (standard/economy/mixed/unknown) separately from the teacher-only baseline.",
            ["coverage"] = new JsonObject
            {
                ["comparable"] = matchedCount,
                ["total"] = totalSessions,
                ["percent"] = totalSessions > 0 ? Math.Round(100.0 * matchedCount / totalSessions, 2) : 0.0,
                ["label"] = $"{matchedCount} of {totalSessions} sessions comparable"
            },
            ["baselineTeacherTokens"] = matchedCount > 0 ? sumB : null,
            ["guidedTeacherTokens"] = matchedCount > 0 ? sumG : null,
            ["estimatedTeacherSavings"] = sumSavings,
            ["savingsPercent"] = percent,
            ["unavailableReasons"] = reasonsObj,
            ["formula"] = "Estimated teacher token savings = B - G where B is the median of successful comparable baseline runs and G is guided teacher usage. Percent = 100 * (B - G) / B for B > 0; negative savings preserved and never counted as local tokens saved.",
            ["externalStudentTokens"] = matchedCount > 0 ? externalMatchedTotal : 0,
            ["externalUsageComplete"] = matchedCount > 0 ? externalComplete : true,
            ["totalCloudGuidedTokens"] = totalCloudGuided,
            ["netCloudTokenDifference"] = netCloudDiff,
            ["tokenUnitsComparable"] = true,
            ["cloudUnitNote"] = "Teacher token savings can coexist with increased total cloud token use when external student tokens are added; units are tokens, not money. Provider/model counts are shown separately.",
            ["externalByModel"] = externalModels,
            ["cost"] = costObj,
            ["note"] = "Estimated teacher token savings never imply subscription quota or money savings; no comparison is run automatically."
        };
    }

    private async Task<JsonObject> BuildUsageSummaryAsync(
        string? projectId, string? range, string? from, string? to,
        string? client, string? teacher, string? worker, string? quality, string? outcome,
        bool includeSynthetic, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var ctx = await LoadUsageContextAsync(projectId, range, from, to, client, teacher, worker, quality, outcome, includeSynthetic, auth, ct);
        var localTotals = new UsageTotals();
        var externalTotals = new UsageTotals();
        foreach (var r in ctx.RealRecords)
        {
            if (r.TargetKind == "external") externalTotals.Add(r);
            else localTotals.Add(r);
        }
        int retries = ctx.RealRecords.Count(r => r.AttemptNumber > 1);
        long elapsedMs = ctx.RealRecords.Sum(r => (long)(r.DurationMs ?? 0));
        int recoveredAttempts = ctx.RealRecords.Count(r => r.RecoveredFromAttempt.HasValue);
        int reviewAttempts = ctx.RealRecords.Count(r => string.Equals(r.AttemptRole, "review", StringComparison.OrdinalIgnoreCase) || string.Equals(r.TaskKind, "review", StringComparison.OrdinalIgnoreCase));
        int failedAttempts = ctx.RealRecords.Count(r => !string.Equals(r.Outcome, "passed", StringComparison.OrdinalIgnoreCase));
        var failureCategories = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in ctx.RealRecords)
        {
            var cat = string.IsNullOrWhiteSpace(r.FailureCategory) ? null : r.FailureCategory;
            if (cat is null)
            {
                if (string.Equals(r.Outcome, "passed", StringComparison.OrdinalIgnoreCase)) continue;
                cat = "unknown";
            }
            failureCategories[cat] = failureCategories.TryGetValue(cat, out var fc) ? fc + 1 : 1;
        }
        int acceptedChanges = ctx.Tasks.Count(t => t.Kind == "implement" && t.AppliedAt.HasValue && (ctx.ProjectFilter is null || t.ProjectId == ctx.ProjectFilter) && t.AppliedAt.Value >= ctx.Range.From && t.AppliedAt.Value < ctx.Range.To);
        var toolTotals = new JsonObject
        {
            ["calls"] = ctx.RealToolTelemetry.Sum(t => (long)t.Calls),
            ["requestBytes"] = ctx.RealToolTelemetry.Sum(t => t.RequestBytes),
            ["responseBytes"] = ctx.RealToolTelemetry.Sum(t => t.ResponseBytes),
            ["waitMs"] = ctx.RealToolTelemetry.Sum(t => t.WaitMs),
            ["durationMs"] = ctx.RealToolTelemetry.Sum(t => t.DurationMs),
            ["errorCalls"] = ctx.RealToolTelemetry.Sum(t => (long)t.ErrorCalls),
            ["retries"] = ctx.RealToolTelemetry.Sum(t => (long)t.Retries),
            ["failureCategories"] = new JsonObject(),
            ["note"] = "Serialized tool bytes are measured separately from tokens and are never treated as token savings."
        };
        var toolFailure = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in ctx.RealToolTelemetry)
            if (!string.IsNullOrWhiteSpace(t.FailureCategory))
                toolFailure[t.FailureCategory!] = toolFailure.TryGetValue(t.FailureCategory!, out var tc) ? tc + 1 : t.ErrorCalls;
        var toolFailObj = new JsonObject();
        foreach (var kv in toolFailure.OrderBy(k => k.Key)) toolFailObj[kv.Key] = kv.Value;
        toolTotals["failureCategories"] = toolFailObj;
        var failureObj = new JsonObject();
        foreach (var kv in failureCategories.OrderBy(k => k.Key)) failureObj[kv.Key] = kv.Value;

        // Sessions considered for teacher/savings in range after filters.
        var sessionsInScope = ctx.RangeSessionIds
            .Where(sid => ctx.TeacherMatchedSessionIds.Contains(sid))
            .Where(sid =>
            {
                if (ctx.WorkerFilter is not null || ctx.QualityFilter is not null || ctx.OutcomeFilter is not null)
                    return ctx.RecordFilterMatchedSessionIds.Contains(sid);
                return true;
            })
            .Where(sid => ctx.TeacherFilter is null || ctx.RealTeacherRows.Any(r => r.SessionId == sid) || ctx.SyntheticTeacherRows.Any(r => r.SessionId == sid))
            .ToList();
        var realTeacherRows = ctx.RealTeacherRows.Where(r => sessionsInScope.Contains(r.SessionId)).ToList();
        var teacherTotals = BuildTeacherTotals(ctx, realTeacherRows, sessionsInScope, out var teacherEvals);
        var savings = BuildSavingsBlock(ctx, sessionsInScope, teacherEvals);

        // Mixed provider totals: teacher sessions by provider/model; external usage by provider/model.
        var mixedTeacher = new JsonArray();
        if (teacherTotals["byModel"] is JsonArray tm)
            foreach (var item in tm) mixedTeacher.Add(item?.DeepClone());
        var externalByModel = new JsonArray();
        foreach (var kv in externalTotals.ByModel.OrderBy(k => k.Key))
        {
            var parts = kv.Key.Split('/', 2);
            externalByModel.Add(new JsonObject
            {
                ["provider"] = parts.Length > 1 ? parts[0] : "",
                ["model"] = parts.Length > 1 ? parts[1] : kv.Key,
                ["attempts"] = kv.Value[0], ["input"] = kv.Value[1], ["output"] = kv.Value[2],
                ["reasoning"] = kv.Value[3], ["cacheRead"] = kv.Value[4], ["cacheWrite"] = kv.Value[5], ["total"] = kv.Value[6]
            });
        }

        // Trend by UTC day. Attempts use attempt end date; teacher uses session completion date.
        var trend = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        JsonObject Day(string key)
        {
            if (!trend.TryGetValue(key, out var d))
            {
                d = new JsonObject
                {
                    ["date"] = key, ["localTokens"] = 0L, ["externalTokens"] = 0L, ["teacherTokens"] = 0L,
                    ["attempts"] = 0L, ["teacherSessions"] = 0L
                };
                trend[key] = d;
            }
            return d;
        }
        void AddTrend(DevelopmentUsageRecord r)
        {
            var day = (r.CompletedAt ?? r.RecordedAt).ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var d = Day(day);
            d["attempts"] = (d["attempts"]?.GetValue<long>() ?? 0) + 1;
            if (r.UsageStatus == "measured" && r.TotalTokens.HasValue)
            {
                var k = r.TargetKind == "external" ? "externalTokens" : "localTokens";
                d[k] = (d[k]?.GetValue<long>() ?? 0) + r.TotalTokens.Value;
            }
        }
        foreach (var r in ctx.RealRecords) AddTrend(r);
        foreach (var (sid, eval) in teacherEvals)
        {
            if (!eval.Available) continue;
            var sess = ctx.SessionMap.TryGetValue(sid, out var s) ? s : null;
            if (sess is null) continue;
            var day = (sess.ClosedAt ?? sess.CreatedAt).ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var d = Day(day);
            d["teacherSessions"] = (d["teacherSessions"]?.GetValue<long>() ?? 0) + 1;
            d["teacherTokens"] = (d["teacherTokens"]?.GetValue<long>() ?? 0) + eval.Total;
        }
        var trendArr = new JsonArray();
        foreach (var kv in trend.OrderBy(k => k.Key)) trendArr.Add(kv.Value);

        // Per-project history.
        var projectIds = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var sid in sessionsInScope) if (ctx.SessionMap.TryGetValue(sid, out var s)) projectIds.Add(s.ProjectId);
        foreach (var r in ctx.RealRecords) projectIds.Add(r.ProjectId);
        var projectsArr = new JsonArray();
        foreach (var pid in projectIds)
        {
            var pRecords = ctx.RealRecords.Where(r => r.ProjectId == pid).ToList();
            var pLocal = new UsageTotals();
            var pExternal = new UsageTotals();
            foreach (var r in pRecords.Where(r => r.TargetKind != "external")) pLocal.Add(r);
            foreach (var r in pRecords.Where(r => r.TargetKind == "external")) pExternal.Add(r);
            var pSessions = sessionsInScope.Where(sid => ctx.SessionMap.TryGetValue(sid, out var s) && s.ProjectId == pid).ToList();
            var pTeacherRows = realTeacherRows.Where(r => r.ProjectId == pid).ToList();
            var pTeacher = BuildTeacherTotals(ctx, pTeacherRows, pSessions, out var pEvals);
            var pSavings = BuildSavingsBlock(ctx, pSessions, pEvals);
            projectsArr.Add(new JsonObject
            {
                ["projectId"] = pid,
                ["sessions"] = pSessions.Count,
                ["localStudent"] = pLocal.ToJson(),
                ["externalStudent"] = pExternal.ToJson(),
                ["teacher"] = pTeacher,
                ["comparableSessions"] = pSavings["comparableSessions"]?.DeepClone(),
                ["totalSessions"] = pSavings["totalSessions"]?.DeepClone(),
                ["estimatedTeacherSavings"] = pSavings["estimatedTeacherSavings"]?.DeepClone(),
                ["savingsPercent"] = pSavings["savingsPercent"]?.DeepClone()
            });
        }

        // Synthetic block: kept entirely out of real totals.
        var synLocal = new UsageTotals();
        var synExternal = new UsageTotals();
        foreach (var r in ctx.SyntheticRecords)
        {
            if (r.TargetKind == "external") synExternal.Add(r); else synLocal.Add(r);
        }
        var synTool = new JsonObject
        {
            ["calls"] = ctx.SyntheticToolTelemetry.Sum(t => (long)t.Calls),
            ["requestBytes"] = ctx.SyntheticToolTelemetry.Sum(t => t.RequestBytes),
            ["responseBytes"] = ctx.SyntheticToolTelemetry.Sum(t => t.ResponseBytes),
            ["waitMs"] = ctx.SyntheticToolTelemetry.Sum(t => t.WaitMs),
            ["durationMs"] = ctx.SyntheticToolTelemetry.Sum(t => t.DurationMs),
            ["errorCalls"] = ctx.SyntheticToolTelemetry.Sum(t => (long)t.ErrorCalls),
            ["retries"] = ctx.SyntheticToolTelemetry.Sum(t => (long)t.Retries)
        };
        var synSessions = ctx.RangeSessionIds.OrderBy(x => x).ToList();
        var synTeacherRows = ctx.SyntheticTeacherRows.Where(r => synSessions.Contains(r.SessionId)).ToList();
        var synTeacher = BuildTeacherTotals(ctx, synTeacherRows, synSessions, out _);
        int synComparisons = ctx.Comparisons.Count(c => IsSyntheticComparison(c, ctx.Baselines));
        int synBaselines = ctx.Baselines.Values.Count(b => b.Synthetic);

        // Recent comparisons (real, in scope) safe view.
        var comparisonsArr = new JsonArray();
        foreach (var c in ctx.Comparisons.Where(c => !IsSyntheticComparison(c, ctx.Baselines))
                     .OrderByDescending(c => c.CompletedAt ?? c.CreatedAt).Take(100))
            comparisonsArr.Add(ComparisonToJson(c));

        var synFailures = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in ctx.SyntheticRecords)
        {
            var cat = string.IsNullOrWhiteSpace(r.FailureCategory) ? null : r.FailureCategory;
            if (cat is null)
            {
                if (string.Equals(r.Outcome, "passed", StringComparison.OrdinalIgnoreCase)) continue;
                cat = "unknown";
            }
            synFailures[cat] = synFailures.TryGetValue(cat, out var sfc) ? sfc + 1 : 1;
        }
        var synFailObj = new JsonObject();
        foreach (var kv in synFailures.OrderBy(k => k.Key)) synFailObj[kv.Key] = kv.Value;
        var synthetic = new JsonObject
        {
            ["excludedFromRealTotals"] = true,
            ["usageRecords"] = ctx.SyntheticRecords.Count,
            ["attempts"] = ctx.SyntheticRecords.Count,
            ["measuredAttempts"] = ctx.SyntheticRecords.Count(r => r.UsageStatus == "measured"),
            ["retries"] = ctx.SyntheticRecords.Count(r => r.AttemptNumber > 1),
            ["recoveredAttempts"] = ctx.SyntheticRecords.Count(r => r.RecoveredFromAttempt.HasValue),
            ["failedAttempts"] = ctx.SyntheticRecords.Count(r => !string.Equals(r.Outcome, "passed", StringComparison.OrdinalIgnoreCase)),
            ["reviewAttempts"] = ctx.SyntheticRecords.Count(r => string.Equals(r.AttemptRole, "review", StringComparison.OrdinalIgnoreCase) || string.Equals(r.TaskKind, "review", StringComparison.OrdinalIgnoreCase)),
            ["failureCategories"] = synFailObj,
            ["localStudent"] = synLocal.ToJson(),
            ["externalStudent"] = synExternal.ToJson(),
            ["teacher"] = synTeacher,
            ["toolTelemetry"] = synTool,
            ["comparisons"] = synComparisons,
            ["baselines"] = synBaselines,
            ["note"] = "Synthetic test records are excluded from real totals and comparisons."
        };

        return new JsonObject
        {
            ["contractVersion"] = "guided-development-v1",
            ["generatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["timezone"] = "UTC",
            ["range"] = RangeJson(ctx.Range),
            ["filters"] = FilterJson(ctx),
            ["collectionEnabled"] = ctx.Settings.UsageHistoryEnabled,
            ["retentionDays"] = ctx.Settings.UsageHistoryRetentionDays,
            ["totals"] = new JsonObject
            {
                ["attempts"] = ctx.RealRecords.Count,
                ["measuredAttempts"] = ctx.RealRecords.Count(r => r.UsageStatus == "measured"),
                ["retries"] = retries,
                ["recoveredAttempts"] = recoveredAttempts,
                ["failedAttempts"] = failedAttempts,
                ["reviewAttempts"] = reviewAttempts,
                ["acceptedChanges"] = acceptedChanges,
                ["failureCategories"] = failureObj,
                ["elapsedMs"] = elapsedMs,
                ["unverified"] = UnverifiedToJson(ctx.RealRecords),
                ["localStudent"] = localTotals.ToJson("local"),
                ["externalStudent"] = externalTotals.ToJson("external"),
                ["teacher"] = teacherTotals,
                ["telemetry"] = toolTotals
            },
            ["savings"] = savings,
            ["mixedProviderTotals"] = new JsonObject
            {
                ["teacherByProviderModel"] = mixedTeacher,
                ["externalByProviderModel"] = externalByModel
            },
            ["trend"] = trendArr,
            ["projects"] = projectsArr,
            ["comparisons"] = comparisonsArr,
            ["synthetic"] = synthetic
        };
    }

    public async Task<JsonObject> GetUsageSummaryAsync(
        string? projectId, string? range, string? from, string? to,
        string? client, string? teacher, string? worker, string? quality, string? outcome,
        bool includeSynthetic, DevelopmentPrincipal auth, CancellationToken ct)
    {
        return await BuildUsageSummaryAsync(projectId, range, from, to, client, teacher, worker, quality, outcome, includeSynthetic, auth, ct);
    }

    public async Task<JsonObject> GetSavingsSummaryAsync(
        string? projectId, string? range, string? from, string? to,
        string? client, string? teacher, string? worker, string? quality, string? outcome,
        bool includeSynthetic, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var full = await BuildUsageSummaryAsync(projectId, range, from, to, client, teacher, worker, quality, outcome, includeSynthetic, auth, ct);
        return new JsonObject
        {
            ["contractVersion"] = full["contractVersion"]?.DeepClone(),
            ["generatedAt"] = full["generatedAt"]?.DeepClone(),
            ["timezone"] = full["timezone"]?.DeepClone(),
            ["range"] = full["range"]?.DeepClone(),
            ["filters"] = full["filters"]?.DeepClone(),
            ["savings"] = full["savings"]?.DeepClone(),
            ["mixedProviderTotals"] = full["mixedProviderTotals"]?.DeepClone(),
            ["comparisons"] = full["comparisons"]?.DeepClone(),
            ["synthetic"] = full["synthetic"]?.DeepClone()
        };
    }

    // ==================== RECORDS / SESSIONS / DRILLDOWN / EXPORT ====================

    public async Task<JsonObject> ListUsageRecordsAsync(
        string? projectId, string? sessionId, string? taskId,
        string? range, string? from, string? to,
        string? client, string? teacher, string? worker, string? quality, string? outcome,
        int limit, int offset, bool includeSynthetic, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var ctx = await LoadUsageContextAsync(projectId, range, from, to, client, teacher, worker, quality, outcome, includeSynthetic, auth, ct);
        IEnumerable<DevelopmentUsageRecord> rows = ctx.RealRecords;
        if (includeSynthetic) rows = ctx.RealRecords.Concat(ctx.SyntheticRecords);
        if (Guid.TryParse(sessionId, out var sid)) rows = rows.Where(r => r.SessionId == sid);
        if (Guid.TryParse(taskId, out var tid)) rows = rows.Where(r => r.TaskId == tid);
        var ordered = rows.OrderByDescending(r => r.CompletedAt ?? r.RecordedAt).ThenByDescending(r => r.Id).ToList();
        limit = Math.Clamp(limit <= 0 ? 100 : limit, 1, 500);
        offset = Math.Max(0, offset);
        var arr = new JsonArray();
        foreach (var r in ordered.Skip(offset).Take(limit)) arr.Add(UsageRecordToJson(r));
        return new JsonObject
        {
            ["total"] = ordered.Count,
            ["limit"] = limit,
            ["offset"] = offset,
            ["records"] = arr,
            ["range"] = RangeJson(ctx.Range),
            ["filters"] = FilterJson(ctx),
            ["timezone"] = "UTC",
            ["privacy"] = "opaque IDs and counters only; no prompts, code, paths or secrets"
        };
    }

    public async Task<JsonObject> ListUsageSessionsAsync(
        string? projectId, string? range, string? from, string? to,
        string? client, string? teacher, string? worker, string? quality, string? outcome,
        int limit, int offset, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var ctx = await LoadUsageContextAsync(projectId, range, from, to, client, teacher, worker, quality, outcome, false, auth, ct);
        var recordsBySession = ctx.RealRecords.Where(r => r.SessionId.HasValue).GroupBy(r => r.SessionId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var sessionIds = ctx.RangeSessionIds
            .Where(sid => ctx.TeacherFilter is null || ctx.RealTeacherRows.Any(r => r.SessionId == sid) || ctx.SyntheticTeacherRows.Any(r => r.SessionId == sid))
            .Where(sid => ctx.WorkerFilter is null && ctx.QualityFilter is null && ctx.OutcomeFilter is null || ctx.RecordFilterMatchedSessionIds.Contains(sid))
            .ToList();
        var sessions = sessionIds.Select(id => ctx.SessionMap[id]).OrderByDescending(s => s.ClosedAt ?? s.CreatedAt).ToList();
        limit = Math.Clamp(limit <= 0 ? 50 : limit, 1, 200);
        offset = Math.Max(0, offset);
        var arr = new JsonArray();
        var teacherBySession = ctx.RealTeacherRows.GroupBy(r => r.SessionId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var s in sessions.Skip(offset).Take(limit))
        {
            var recs = recordsBySession.TryGetValue(s.Id, out var list) ? list : [];
            var local = new UsageTotals(); var ext = new UsageTotals();
            foreach (var r in recs) { if (r.TargetKind == "external") ext.Add(r); else local.Add(r); }
            var eval = EvaluateTeacherRows(teacherBySession.TryGetValue(s.Id, out var tr) ? tr : []);
            arr.Add(new JsonObject
            {
                ["sessionId"] = s.Id,
                ["projectId"] = s.ProjectId,
                ["clientId"] = s.ClientId,
                ["state"] = s.State,
                ["createdAt"] = s.CreatedAt.ToUniversalTime().ToString("O"),
                ["closedAt"] = s.ClosedAt?.ToUniversalTime().ToString("O"),
                ["completionDate"] = (s.ClosedAt ?? s.CreatedAt).ToUniversalTime().ToString("O"),
                ["attempts"] = recs.Count,
                ["retries"] = recs.Count(r => r.AttemptNumber > 1),
                ["localTotal"] = local.Total,
                ["externalTotal"] = ext.Total,
                ["localMeasuredAttempts"] = local.Measured,
                ["externalMeasuredAttempts"] = ext.Measured,
                ["teacherTotal"] = eval.Available ? eval.Total : null,
                ["teacherComplete"] = eval.Available && eval.Complete,
                ["teacherReason"] = eval.Reason,
                ["teacherUserReported"] = true,
                ["teacherSource"] = TeacherSourceLabel(eval),
                ["teacherBridge"] = eval.Bridge,
                ["teacherMissingCounters"] = eval.MissingCounters,
                ["teacherPartialCountersIncluded"] = true
            });
        }
        return new JsonObject
        {
            ["total"] = sessions.Count,
            ["limit"] = limit,
            ["offset"] = offset,
            ["sessions"] = arr,
            ["range"] = RangeJson(ctx.Range),
            ["timezone"] = "UTC"
        };
    }

    public async Task<JsonObject> GetUsageDrilldownAsync(string? projectId, Guid sessionId, DevelopmentPrincipal auth, CancellationToken ct)
    {
        var session = await _db.DevelopmentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (!auth.CanAccessProject(session.ProjectId))
            throw new DevelopmentApiException(404, "session_not_found", "session not found");
        if (!string.IsNullOrWhiteSpace(projectId) && RequireProjectId(projectId) != session.ProjectId)
            throw new DevelopmentApiException(404, "session_not_found", "session does not belong to this project");
        var tasks = await _db.DevelopmentTasks.AsNoTracking().Where(t => t.SessionId == sessionId).ToListAsync(ct);
        tasks = tasks.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToList();
        var records = await _db.DevelopmentUsageRecords.AsNoTracking().Where(r => r.SessionId == sessionId).ToListAsync(ct);
        var teacherRows = await _db.DevelopmentTeacherUsage.AsNoTracking().Where(r => r.SessionId == sessionId).ToListAsync(ct);
        var comparisons = await _db.DevelopmentSavingsComparisons.AsNoTracking().Where(c => c.SessionId == sessionId).ToListAsync(ct);
        var baselines = await _db.DevelopmentBaselines.AsNoTracking().Where(b => b.ProjectId == session.ProjectId).ToListAsync(ct);
        var baselineMap = baselines.ToDictionary(b => b.Id);

        var tasksArr = new JsonArray();
        foreach (var t in tasks)
        {
            var taskRecords = records.Where(r => r.TaskId == t.Id).OrderBy(r => r.AttemptNumber).ThenBy(r => r.RecordedAt).ToList();
            var recArr = new JsonArray();
            foreach (var r in taskRecords) recArr.Add(UsageRecordToJson(r));
            var taskTeacher = teacherRows.Where(r => r.TaskId == t.Id).OrderBy(r => r.RecordedAt).ToList();
            var teacherArr = new JsonArray();
            foreach (var r in taskTeacher) teacherArr.Add(TeacherUsageToJson(r));
            tasksArr.Add(new JsonObject
            {
                ["taskId"] = t.Id,
                ["parentTaskId"] = t.ParentTaskId,
                ["kind"] = t.Kind,
                ["state"] = t.State,
                ["mode"] = t.Mode,
                ["quality"] = t.Quality,
                ["createdAt"] = t.CreatedAt.ToUniversalTime().ToString("O"),
                ["completedAt"] = t.CompletedAt?.ToUniversalTime().ToString("O"),
                ["createdUsageRecords"] = recArr.Count > 0,
                ["attempts"] = recArr,
                ["teacherUsage"] = teacherArr
            });
        }
        var teacherArrAll = new JsonArray();
        foreach (var r in teacherRows.OrderBy(r => r.RecordedAt)) teacherArrAll.Add(TeacherUsageToJson(r));
        var cmpArr = new JsonArray();
        foreach (var c in comparisons.OrderByDescending(c => c.CompletedAt ?? c.CreatedAt)) cmpArr.Add(ComparisonToJson(c));
        var local = new UsageTotals(); var ext = new UsageTotals();
        foreach (var r in records.Where(r => !r.Synthetic))
        {
            if (r.TargetKind == "external") ext.Add(r); else local.Add(r);
        }
        return new JsonObject
        {
            ["session"] = new JsonObject
            {
                ["sessionId"] = session.Id,
                ["projectId"] = session.ProjectId,
                ["clientId"] = session.ClientId,
                ["state"] = session.State,
                ["createdAt"] = session.CreatedAt.ToUniversalTime().ToString("O"),
                ["closedAt"] = session.ClosedAt?.ToUniversalTime().ToString("O"),
                ["completionDate"] = (session.ClosedAt ?? session.CreatedAt).ToUniversalTime().ToString("O"),
                ["startingRevision"] = ComputeSessionStartingRevision(tasks),
                ["goalFingerprint"] = ComputeSessionGoalFingerprint(tasks)
            },
            ["startingRevision"] = ComputeSessionStartingRevision(tasks),
            ["goalFingerprint"] = ComputeSessionGoalFingerprint(tasks),
            ["timezone"] = "UTC",
            ["totals"] = new JsonObject
            {
                ["attempts"] = records.Count(r => !r.Synthetic),
                ["localStudent"] = local.ToJson("local"),
                ["externalStudent"] = ext.ToJson("external"),
                ["unverified"] = UnverifiedToJson(records.Where(r => !r.Synthetic)),
                ["syntheticRecords"] = records.Count(r => r.Synthetic)
            },
            ["tasks"] = tasksArr,
            ["teacherUsage"] = teacherArrAll,
            ["comparisons"] = cmpArr,
            ["privacy"] = "opaque IDs and counters only; no prompts, code, paths or secrets"
        };
    }

    private static string CsvEscape(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }

    public async Task<(string ContentType, string Content, string FileName)> BuildUsageExportAsync(
        string? projectId, string? range, string? from, string? to,
        string? client, string? teacher, string? worker, string? quality, string? outcome,
        string format, DevelopmentPrincipal auth, CancellationToken ct)
    {
        format = (format ?? "json").Trim().ToLowerInvariant();
        if (format is not ("json" or "csv"))
            throw new DevelopmentApiException(400, "invalid_format", "format must be json or csv");
        var ctx = await LoadUsageContextAsync(projectId, range, from, to, client, teacher, worker, quality, outcome, false, auth, ct);
        var summary = await BuildUsageSummaryAsync(projectId, range, from, to, client, teacher, worker, quality, outcome, false, auth, ct);
        var records = ctx.RealRecords.OrderByDescending(r => r.CompletedAt ?? r.RecordedAt).ToList();
        var teacherRows = ctx.AllTeacherRows.OrderBy(r => r.RecordedAt).ToList();
        var comparisons = ctx.Comparisons.OrderByDescending(c => c.CompletedAt ?? c.CreatedAt).ToList();
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        if (format == "json")
        {
            var recArr = new JsonArray();
            foreach (var r in records) recArr.Add(UsageRecordToJson(r));
            var tArr = new JsonArray();
            foreach (var r in teacherRows) tArr.Add(TeacherUsageToJson(r));
            var cArr = new JsonArray();
            foreach (var c in comparisons) cArr.Add(ComparisonToJson(c));
            var ttArr = new JsonArray();
            foreach (var t in ctx.RealToolTelemetry.OrderByDescending(t => t.RecordedAt)) ttArr.Add(ToolTelemetryToJson(t));
            var payload = new JsonObject
            {
                ["exportVersion"] = 1,
                ["exportType"] = "guided-development-usage",
                ["generatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                ["timezone"] = "UTC",
                ["range"] = RangeJson(ctx.Range),
                ["filters"] = FilterJson(ctx),
                ["privacy"] = "opaque IDs and counters only; no prompts, code, paths or secrets",
                ["summary"] = summary,
                ["usageRecords"] = recArr,
                ["teacherUsage"] = tArr,
                ["comparisons"] = cArr,
                ["toolTelemetry"] = ttArr
            };
            return ("application/json", payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), $"guided-usage-{stamp}.json");
        }
        var headers = new[]
        {
            "recordType", "id", "projectId", "sessionId", "taskId", "parentTaskId", "attemptNumber", "attemptId",
            "role", "targetKind", "targetAlias", "provider", "model", "workerPreset", "mode", "quality", "state",
            "outcome", "usageMappingVersion", "input", "output", "reasoning", "cacheRead", "cacheWrite", "total",
            "usageSource", "usageStatus", "legacyPartial", "excludedFromVerified", "synthetic", "provenance",
            "startedAt", "completedAt", "recordedAt", "teacherClient", "teacherModel", "measurementSource",
            "measurementKind", "seriesId", "sequence", "importId", "windowStart", "windowEnd", "completeness",
            "userReported", "correctsId", "supersededById"
        };
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", headers));
        foreach (var r in records)
        {
            var row = new[]
            {
                "usage", r.Id.ToString(), r.ProjectId, r.SessionId?.ToString() ?? "", r.TaskId.ToString(),
                r.ParentTaskId?.ToString() ?? "", r.AttemptNumber.ToString(CultureInfo.InvariantCulture), r.AttemptId?.ToString() ?? "",
                r.AttemptRole, r.TargetKind, r.TargetAlias ?? "", r.Provider ?? "", r.Model ?? "", r.WorkerPreset ?? "",
                r.Mode, r.Quality, r.State, r.Outcome, r.UsageMappingVersion.ToString(CultureInfo.InvariantCulture),
                r.RawInput?.ToString(CultureInfo.InvariantCulture) ?? "", r.RawOutput?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.RawReasoning?.ToString(CultureInfo.InvariantCulture) ?? "", r.RawCacheRead?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.RawCacheWrite?.ToString(CultureInfo.InvariantCulture) ?? "", r.TotalTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.UsageSource, r.UsageStatus, r.LegacyPartial.ToString().ToLowerInvariant(), r.ExcludedFromVerified.ToString().ToLowerInvariant(),
                r.Synthetic.ToString().ToLowerInvariant(), r.Provenance, r.StartedAt.ToUniversalTime().ToString("O"),
                r.CompletedAt?.ToUniversalTime().ToString("O") ?? "", r.RecordedAt.ToUniversalTime().ToString("O"),
                "", "", "", "", "", "", "", "", "", "", "", "", ""
            };
            sb.AppendLine(string.Join(",", row.Select(CsvEscape)));
        }
        foreach (var r in teacherRows)
        {
            var row = new[]
            {
                "teacher", r.Id.ToString(), r.ProjectId, r.SessionId.ToString(), r.TaskId?.ToString() ?? "", "", "", "",
                "", "", "", r.Provider ?? "", r.TeacherModel, "", "", "", "", "", r.UsageMappingVersion.ToString(CultureInfo.InvariantCulture),
                r.RawInput?.ToString(CultureInfo.InvariantCulture) ?? "", r.RawOutput?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.RawReasoning?.ToString(CultureInfo.InvariantCulture) ?? "", r.RawCacheRead?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.RawCacheWrite?.ToString(CultureInfo.InvariantCulture) ?? "", r.TotalTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.MeasurementSource, "user_reported", "false", "false", r.Synthetic.ToString().ToLowerInvariant(), "teacher_entry",
                r.WindowStart.ToUniversalTime().ToString("O"), r.WindowEnd.ToUniversalTime().ToString("O"), r.RecordedAt.ToUniversalTime().ToString("O"),
                r.TeacherClient, r.TeacherModel, r.MeasurementSource, r.MeasurementKind, r.SeriesId,
                r.Sequence.ToString(CultureInfo.InvariantCulture), r.ImportId ?? "", r.WindowStart.ToUniversalTime().ToString("O"),
                r.WindowEnd.ToUniversalTime().ToString("O"), r.Completeness, r.UserReported.ToString().ToLowerInvariant(),
                r.CorrectsId?.ToString() ?? "", r.SupersededById?.ToString() ?? ""
            };
            sb.AppendLine(string.Join(",", row.Select(CsvEscape)));
        }
        return ("text/csv; charset=utf-8", sb.ToString(), $"guided-usage-{stamp}.csv");
    }
}
