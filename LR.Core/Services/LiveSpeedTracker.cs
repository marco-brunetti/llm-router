using System.Collections.Concurrent;

using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Thread-safe, singleton implementation of <see cref="ILiveSpeedTracker"/>. Each server keeps
/// its own small state guarded by a private lock; token events are aggregated across every
/// in-flight stream on that server so parallel requests don't under-report the rate.
/// </summary>
public sealed class LiveSpeedTracker : ILiveSpeedTracker
{
    /// <summary>Window over which the live generation rate is measured.</summary>
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    /// <summary>Floor for the measurement span, so the first few tokens don't report a huge rate.</summary>
    private static readonly TimeSpan MinimumWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>An active state with no update for this long is projected as idle.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, ServerState> _states = new();

    public LiveSpeedTracker(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public void RequestStarted(Guid serverId, Guid? presetId)
    {
        var now = _time.GetUtcNow();
        var state = _states.GetOrAdd(serverId, static _ => new ServerState());
        lock (state.Sync)
        {
            // The first request for a different preset invalidates the previous model's last
            // values; the dashboard also compares preset ids, so this is belt and braces.
            if (presetId.HasValue && state.PresetId != presetId)
            {
                if (state.PresetId.HasValue)
                    ClearLastCompleted(state);
                state.LivePromptTokensPerSecond = null;
                state.PresetId = presetId;
            }

            var previousPhase = state.Phase;
            state.ActiveRequests++;
            SetPhase(state, now, previousPhase);
            state.LastActivityAt = now;
        }
    }

    /// <inheritdoc />
    public void FirstToken(Guid serverId)
    {
        var now = _time.GetUtcNow();
        if (!_states.TryGetValue(serverId, out var state))
            return;

        lock (state.Sync)
        {
            // Ignore a late first-token callback for a request that was already completed: a
            // completion is what decrements ActiveRequests, so this can only be a stale path.
            if (state.ActiveRequests <= 0)
                return;

            var previousPhase = state.Phase;
            if (state.GeneratingRequests < state.ActiveRequests)
                state.GeneratingRequests++;
            SetPhase(state, now, previousPhase);
            state.LastActivityAt = now;
        }
    }

    /// <inheritdoc />
    public void AddTokens(Guid serverId, int tokens)
    {
        if (tokens <= 0)
            return;

        var now = _time.GetUtcNow();
        if (!_states.TryGetValue(serverId, out var state))
            return;

        lock (state.Sync)
        {
            // A token event without a started request can only be a late/stale callback; letting
            // it create live state would make an idle server look busy.
            if (state.ActiveRequests <= 0)
                return;

            var previousPhase = state.Phase;
            // Tokens imply generation even if the provider's first-token callback was missed.
            if (state.GeneratingRequests < state.ActiveRequests)
                state.GeneratingRequests++;

            var cutoff = now - Window;
            state.TokenEvents.RemoveAll(e => e.At < cutoff);
            state.TokenEvents.Add(new TokenEvent(now, tokens));

            SetPhase(state, now, previousPhase);
            state.LastActivityAt = now;
        }
    }

    /// <inheritdoc />
    public void Heartbeat(Guid serverId)
    {
        if (!_states.TryGetValue(serverId, out var state))
            return;

        var now = _time.GetUtcNow();
        lock (state.Sync)
        {
            // Only an in-flight request can be kept alive; a heartbeat that arrives after the
            // last completion (a race with the request's cancellation) must not resurrect it.
            if (state.ActiveRequests <= 0)
                return;

            // Deliberately does not touch Phase or PhaseStartedAt: a long prefill keeps its
            // original start time and stays in Prefilling.
            state.LastActivityAt = now;
        }
    }

    /// <inheritdoc />
    public void ReportPromptTokensPerSecond(Guid serverId, double? value)
    {
        if (!_states.TryGetValue(serverId, out var state))
            return;

        lock (state.Sync)
        {
            // The value belongs to the current request only. Without an in-flight request there
            // is nothing to show; drop any stale value rather than keeping it as a "last" rate.
            state.LivePromptTokensPerSecond = state.ActiveRequests > 0 && value is > 0
                ? value
                : null;
        }
    }

    /// <inheritdoc />
    public void RequestCompleted(Guid serverId, RouteResponse response)
    {
        var now = _time.GetUtcNow();
        var state = _states.GetOrAdd(serverId, static _ => new ServerState());
        lock (state.Sync)
        {
            var prompt = response is null ? null : PromptTokensPerSecond(response);
            var generation = response is null ? null : GenerationTokensPerSecond(response);
            if (prompt.HasValue)
                state.LastPromptTokensPerSecond = prompt;
            if (generation.HasValue)
                state.LastGenerationTokensPerSecond = generation;

            // A response with no timings still marks "last completed"; the rates stay at their
            // previous values rather than being wiped by an engine that reported nothing.
            state.LastCompletedAt = now;
            // If the finished request produced output it was one of the generating requests; a
            // response with no generated tokens came from a prefill-only path and must not
            // consume another request's generating slot.
            FinishRequest(state, now, producedOutput: response is not null
                && (response.GeneratedTokenCount > 0 || response.GenerationMs > 0));
        }
    }

    /// <inheritdoc />
    public void RequestFailed(Guid serverId)
    {
        var now = _time.GetUtcNow();
        if (!_states.TryGetValue(serverId, out var state))
            return;

        lock (state.Sync)
        {
            // Without a response there is no way to tell which parallel request failed. If every
            // active request was generating, the failed one must have been one of them.
            FinishRequest(state, now, producedOutput: state.ActiveRequests > 0
                && state.GeneratingRequests >= state.ActiveRequests);
        }
    }

    /// <inheritdoc />
    public void Reset(Guid serverId)
    {
        _states.TryRemove(serverId, out _);
    }

    /// <inheritdoc />
    public LiveSpeedSnapshot? Get(Guid serverId)
    {
        if (!_states.TryGetValue(serverId, out var state))
            return null;

        var now = _time.GetUtcNow();
        lock (state.Sync)
        {
            return BuildSnapshot(serverId, state, now);
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<Guid, LiveSpeedSnapshot> Snapshot()
    {
        var now = _time.GetUtcNow();
        var result = new Dictionary<Guid, LiveSpeedSnapshot>(_states.Count);

        foreach (var (serverId, state) in _states)
        {
            lock (state.Sync)
            {
                result[serverId] = BuildSnapshot(serverId, state, now);
            }
        }

        return result;
    }

    private LiveSpeedSnapshot BuildSnapshot(Guid serverId, ServerState state, DateTimeOffset now)
    {
        // Protect against a provider path that exits without calling RequestCompleted/Failed
        // (crash, abandoned enumerator): project it as idle rather than showing a frozen live
        // rate forever. The underlying counters are left alone so a genuinely slow prefill that
        // finally produces a token lights back up on the next update.
        bool stale = state.ActiveRequests > 0 && now - state.LastActivityAt > StaleAfter;
        var phase = stale ? LiveSpeedPhase.Idle : state.Phase;
        int active = stale ? 0 : state.ActiveRequests;

        double? liveGeneration = null;
        if (phase == LiveSpeedPhase.Generating)
            liveGeneration = ComputeLiveGeneration(state, now);

        return new LiveSpeedSnapshot(
            serverId,
            state.PresetId,
            phase,
            PromptTokensPerSecond: phase == LiveSpeedPhase.Idle ? null : state.LivePromptTokensPerSecond,
            GenerationTokensPerSecond: liveGeneration,
            state.LastPromptTokensPerSecond,
            state.LastGenerationTokensPerSecond,
            phase == LiveSpeedPhase.Idle ? null : state.PhaseStartedAt,
            state.LastCompletedAt,
            active);
    }

    private static double? ComputeLiveGeneration(ServerState state, DateTimeOffset now)
    {
        // Events older than the window can never contribute again; prune them so this stays O(n)
        // over only the current window.
        var cutoff = now - Window;
        state.TokenEvents.RemoveAll(e => e.At < cutoff);
        if (state.TokenEvents.Count == 0)
            return null;

        long tokens = 0;
        foreach (var evt in state.TokenEvents)
            tokens += evt.Tokens;
        if (tokens <= 0)
            return null;

        var span = now - (state.PhaseStartedAt ?? state.LastActivityAt);
        if (span < MinimumWindow)
            span = MinimumWindow;
        else if (span > Window)
            span = Window;

        return tokens / span.TotalSeconds;
    }

    private void FinishRequest(ServerState state, DateTimeOffset now, bool producedOutput)
    {
        var previousPhase = state.Phase;
        state.ActiveRequests = Math.Max(0, state.ActiveRequests - 1);
        if (producedOutput && state.GeneratingRequests > 0)
            state.GeneratingRequests--;
        state.GeneratingRequests = Math.Clamp(state.GeneratingRequests, 0, state.ActiveRequests);

        // Live values belong to an in-flight request; forget them once the server goes idle.
        if (state.ActiveRequests == 0)
        {
            state.TokenEvents.Clear();
            state.LivePromptTokensPerSecond = null;
        }

        SetPhase(state, now, previousPhase);
        state.LastActivityAt = now;
    }

    private static void SetPhase(ServerState state, DateTimeOffset now, LiveSpeedPhase previousPhase)
    {
        var phase = state.ActiveRequests == 0
            ? LiveSpeedPhase.Idle
            : state.GeneratingRequests > 0
                ? LiveSpeedPhase.Generating
                : LiveSpeedPhase.Prefilling;

        state.Phase = phase;

        if (phase == LiveSpeedPhase.Idle)
        {
            state.PhaseStartedAt = null;
        }
        else if (previousPhase != phase || state.PhaseStartedAt is null)
        {
            state.PhaseStartedAt = now;
        }
    }

    private static void ClearLastCompleted(ServerState state)
    {
        state.LastPromptTokensPerSecond = null;
        state.LastGenerationTokensPerSecond = null;
        state.LastCompletedAt = null;
    }

    /// <summary>
    /// Prefill rate for a completed request: the engine-reported rate wins (it excludes cached
    /// prompt tokens), otherwise tokens over the reported prompt-processing time.
    /// </summary>
    private static double? PromptTokensPerSecond(RouteResponse response)
    {
        if (response.PromptTokensPerSecond is > 0)
            return response.PromptTokensPerSecond;

        if (response.PromptProcessingMs > 0 && response.PromptTokensProcessed > 0)
            return response.PromptTokensProcessed / response.PromptProcessingMs * 1000.0;

        return null;
    }

    /// <summary>Generation rate for a completed request.</summary>
    private static double? GenerationTokensPerSecond(RouteResponse response)
    {
        if (response.GenerationMs > 0 && response.GeneratedTokenCount > 0)
            return response.GeneratedTokenCount / response.GenerationMs * 1000.0;

        return null;
    }

    private readonly record struct TokenEvent(DateTimeOffset At, int Tokens);

    private sealed class ServerState
    {
        public object Sync { get; } = new();

        public Guid? PresetId { get; set; }
        public LiveSpeedPhase Phase { get; set; } = LiveSpeedPhase.Idle;
        public DateTimeOffset? PhaseStartedAt { get; set; }
        public int ActiveRequests { get; set; }
        public int GeneratingRequests { get; set; }
        public DateTimeOffset LastActivityAt { get; set; }
        public DateTimeOffset? LastCompletedAt { get; set; }
        public double? LivePromptTokensPerSecond { get; set; }
        public double? LastPromptTokensPerSecond { get; set; }
        public double? LastGenerationTokensPerSecond { get; set; }
        public List<TokenEvent> TokenEvents { get; } = new();
    }
}
