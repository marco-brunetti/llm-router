using System.Net.WebSockets;
using System.Text.RegularExpressions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Providers.LlamaCpp;

/// <summary>
/// Runs llama.cpp's <c>llama-server</c>. Launch arguments come from <see cref="LlamaCppArgBuilder"/>;
/// per-request prompt/generation timings are scraped from the server's stdout by
/// <see cref="LlamaCppStdoutParser"/> and correlated to requests by
/// <see cref="LlamaCppTimingCoordinator"/>. Everything else is shared in
/// <see cref="ManagedServerProviderBase"/>.
///
/// Live prompt-processing progress comes from the default <c>/slots</c> endpoint
/// (<c>n_prompt_tokens_processed</c>), so the dashboard can show the current request's prompt
/// rate like PolyStrata does. When a build lacks that field, the Prometheus counters are read
/// instead, but only if the preset enables <c>--metrics</c> (<see cref="ModelPreset.MetricsEndpoint"/>).
/// </summary>
public partial class LlamaCppProvider : ManagedServerProviderBase, IRealtimeBackendProvider
{
    public override ServerEngine Engine => ServerEngine.LlamaCpp;

    /// <summary>The <c>llama-server</c> executable name for this OS.</summary>
    public static string ServerExecutableName =>
        OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";

    private readonly LlamaCppArgBuilder _argBuilder = new();
    private readonly LlamaCppStdoutParser _stdoutParser = new();
    private readonly LlamaCppTimingCoordinator _timingCoordinator;
    private readonly LlamaCppPrefillRateTracker _prefillTracker = new();
    private readonly ILogger<LlamaCppProvider> _logger;

    /// <summary>Whether the current launch passed <c>--metrics</c>; resolved lazily after a reattach.</summary>
    private volatile bool _metricsEnabled;
    private volatile bool _metricsEnabledResolved;

    public LlamaCppProvider(
        ILogger<LlamaCppProvider> logger,
        ILogger<LlamaCppTimingCoordinator> timingLogger,
        IServiceScopeFactory scopeFactory)
        : base(logger, scopeFactory)
    {
        _logger = logger;
        _timingCoordinator = new LlamaCppTimingCoordinator(timingLogger);
    }

    protected override ServerLaunchSpec BuildLaunchSpec(ModelPreset preset)
    {
        // Remember the opt-in for the runtime-usage refresh, which runs after the launch.
        _metricsEnabled = preset.MetricsEndpoint == true;
        _metricsEnabledResolved = true;

        string executablePath = ResolveServerExecutable("llama-server");

        _argBuilder.Port = Port;
        var args = _argBuilder.Build(preset);

        // A remote llama-server must accept the router's connections from the network; it binds
        // 127.0.0.1 by default. A preset that sets its own --host keeps it.
        if (IsRemote && string.IsNullOrWhiteSpace(preset.Host))
            args.AddRange(["--host", ListenAddress]);

        return new ServerLaunchSpec(executablePath, args, InstallFolderPath);
    }

    // Older builds log "main: model loaded" / "llama_server: model loaded"; current ones (b12xxx)
    // prefix a timestamp and a truncated function name: "... srv  server_run_i: model loaded".
    // Matched on the ": model loaded" suffix so either format is recognised.
    protected override bool IsModelLoadedLine(string line) => ModelLoadedRegex().IsMatch(line);

    protected override int? TryParseListeningPort(string line)
    {
        var match = ListeningOnRegex().Match(line);
        return match.Success ? int.Parse(match.Groups[1].Value) : null;
    }

    /// <summary>Exposed for tests: whether a llama-server output line marks the model as loaded.</summary>
    public static bool IsModelLoadedMarker(string line) => ModelLoadedRegex().IsMatch(line);

    /// <summary>Exposed for tests: the port in a llama-server "listening on" line, or null.</summary>
    public static int? ParseListeningPort(string line) =>
        ListeningOnRegex().Match(line) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;

    protected override void OnOutputLine(string line)
    {
        var timingEvent = _stdoutParser.ParseLine(line);
        if (timingEvent != null)
            _timingCoordinator.ProcessEvent(timingEvent);
    }

    // Register each request for timing data collection from stdout.
    protected override void OnRequestStarting(RouteResponse response)
    {
        _timingCoordinator.EnqueuePending(DateTimeOffset.UtcNow, response);
        _logger.LogInformation("[Stats] Enqueued request.");
    }

    // By the time a response is complete, stdout parsing should have captured its timing.
    protected override void OnRequestCompleted(RouteResponse response)
    {
        _timingCoordinator.MergeTimingData(response);
        _logger.LogInformation("[Stats] After merge - PromptMs={PromptMs:F0}, GenMs={GenMs:F0}, TotalMs={TotalMs:F0}, TokensProcessed={Tokens}",
            response.PromptProcessingMs, response.GenerationMs, response.TotalLatencyMs, response.PromptTokensProcessed);
    }

    /// <summary>A restart or stop invalidates the cumulative-counter baseline.</summary>
    protected override void OnRuntimeStateReset() => _prefillTracker.Reset();

    /// <summary>
    /// Keeps the inherited <c>/slots</c> refresh and derives the current request's prefill rate
    /// from it. The primary source is <c>n_prompt_tokens_processed</c>: it advances while prompt
    /// tokens are being processed and stops during generation, so the delta between successive
    /// scrapes is the live rate and an unchanged value retains the request's last measured rate.
    /// When the build does not expose the field, the Prometheus <c>prompt_tokens_total</c> counter
    /// is used instead (only with <c>--metrics</c>). Best-effort: any failure is swallowed and the
    /// previous snapshot/rate stays in place.
    /// </summary>
    public override async Task RefreshRuntimeUsageAsync(CancellationToken cancellationToken = default)
    {
        await base.RefreshRuntimeUsageAsync(cancellationToken);

        // /slots is on by default and carries live prefill progress on current builds. When it is
        // present it is authoritative: do not let the cumulative Prometheus counter (which is 0
        // for the whole first prefill on affected builds) override it.
        if (TryUpdateSlotPrefillSpeed())
            return;

        if (string.IsNullOrEmpty(ServerUrl) || !IsMetricsEnabled())
            return;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));

            var (status, body) = await SendServerRequestAsync(HttpMethod.Get, "/metrics", null, cts.Token);
            if ((int)status is < 200 or >= 300)
                return;

            var metrics = LlamaCppMetricsParser.Parse(body);
            if (!metrics.Parsed)
                return;

            // requests_processing is 0 only between requests. Forget the previous request's
            // baseline so a long idle gap is never folded into the next prefill's delta.
            if (metrics.RequestsProcessing is int processing && processing <= 0)
            {
                _prefillTracker.Reset();
                UpdateRuntimeUsagePrefillSpeed(null);
                return;
            }

            if (metrics.PromptTokensTotal is not double promptTokens)
                return;

            double? rate = _prefillTracker.Observe(promptTokens, DateTimeOffset.UtcNow);
            if (rate is double measured)
                UpdateRuntimeUsagePrefillSpeed(measured);
            else if (_prefillTracker.LastRate is double retained)
                UpdateRuntimeUsagePrefillSpeed(retained);
            else
                UpdateRuntimeUsagePrefillSpeed(null);
        }
        catch
        {
            // Ignore — the metrics endpoint is optional and the next tick retries. Keep the last
            // measured rate visible if this was a transient read failure during a request.
            if (_prefillTracker.LastRate is double retained)
                UpdateRuntimeUsagePrefillSpeed(retained);
        }
    }

    /// <summary>
    /// Feeds the <c>/slots</c> prefill progress into the rate tracker. Returns false when the
    /// snapshot has no <c>n_prompt_tokens_processed</c> (older build), leaving the caller free to
    /// use the Prometheus fallback. Returns true when the slot path handled the tick.
    /// </summary>
    private bool TryUpdateSlotPrefillSpeed()
    {
        if (RuntimeUsage is not { PromptTokensProcessed: int processed } usage)
            return false;

        bool busy = usage.BusySlots is int slots && slots > 0;
        double? rate = _prefillTracker.ObserveSlotProgress(processed, busy, DateTimeOffset.UtcNow);
        if (rate is double measured)
            UpdateRuntimeUsagePrefillSpeed(measured);
        else
            UpdateRuntimeUsagePrefillSpeed(_prefillTracker.LastRate);

        return true;
    }

    /// <summary>
    /// The preset's <c>MetricsEndpoint</c> opt-in. Normally remembered from
    /// <see cref="BuildLaunchSpec"/>; after reattaching to a server started by a previous router
    /// process, it is read from the server's active preset once.
    /// </summary>
    private bool IsMetricsEnabled()
    {
        if (_metricsEnabledResolved)
            return _metricsEnabled;

        _metricsEnabledResolved = true;
        try
        {
            if (ServerInstance?.ActivePresetId is not Guid presetId)
                return false;

            using var scope = ScopeFactory.CreateScope();
            var preset = scope.ServiceProvider.GetRequiredService<IPresetManager>().GetById(presetId);
            _metricsEnabled = preset?.MetricsEndpoint == true;
        }
        catch
        {
            // Best-effort: a missing preset/DB just means no live PP.
        }

        return _metricsEnabled;
    }

    // llama.cpp's OpenAI-compatible endpoint has historically been driven by ?stream=true;
    // its Anthropic endpoint takes "stream" as a body field only (like the real Claude API).
    protected override string OpenAiStreamingEndpoint => "/v1/chat/completions?stream=true";

    /// <summary>
    /// Opens a WebSocket from the router directly to the running llama.cpp server's native
    /// <c>/v1/realtime</c> endpoint (remote backends over LAN, local over loopback, exactly like
    /// HTTP requests). The router's client API key is never forwarded; only the preset's own
    /// backend <c>--api-key</c>, when configured, is sent as a bearer token.
    /// </summary>
    public async Task<WebSocket> ConnectRealtimeAsync(
        ModelPreset preset,
        string? queryString,
        IReadOnlyList<string>? subProtocols,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(ServerUrl))
            throw new InvalidOperationException("The llama.cpp server is not running.");

        var uri = BuildRealtimeWebSocketUri(ServerUrl, queryString);
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.CollectHttpResponseDetails = true;
        if (!string.IsNullOrWhiteSpace(preset.ApiKey))
            socket.Options.SetRequestHeader("Authorization", $"Bearer {preset.ApiKey}");
        if (subProtocols is not null)
        {
            foreach (var protocol in subProtocols)
            {
                try
                {
                    socket.Options.AddSubProtocol(protocol);
                }
                catch (ArgumentException ex)
                {
                    socket.Dispose();
                    throw new ArgumentException($"Invalid WebSocket subprotocol '{protocol}'.", nameof(subProtocols), ex);
                }
            }
        }

        try
        {
            await socket.ConnectAsync(uri, cancellationToken);
            return socket;
        }
        catch (WebSocketException ex)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            var message = status is { } code
                ? $"llama.cpp realtime WebSocket handshake failed with HTTP {(int)code}."
                : $"llama.cpp realtime WebSocket handshake failed: {ex.Message}";
            throw new HttpRequestException(message, ex, status);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Converts the backend's HTTP base URL into the <c>ws(s)://host:port/v1/realtime</c> URI,
    /// carrying the query through unchanged (with an optional leading <c>?</c>).
    /// </summary>
    public static Uri BuildRealtimeWebSocketUri(string serverUrl, string? queryString)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException($"Invalid server URL '{serverUrl}'.", nameof(serverUrl));

        var builder = new UriBuilder(baseUri)
        {
            Scheme = baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            Path = "/v1/realtime",
            Query = queryString?.TrimStart('?') ?? string.Empty,
        };
        return builder.Uri;
    }

    [GeneratedRegex(@"\w+:\s+listening\s+on\s+https?://[^\s]*:(\d+)")]
    private static partial Regex ListeningOnRegex();

    [GeneratedRegex(@"\w+:\s+model loaded\s*$")]
    private static partial Regex ModelLoadedRegex();
}
