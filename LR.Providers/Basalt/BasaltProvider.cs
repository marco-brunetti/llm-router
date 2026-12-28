using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using LR.Core.Agents;
using LR.Core.Models;
using LR.Core.Services.EngineBuilds;
using LR.Providers.LlamaCpp;

namespace LR.Providers.Basalt;

/// <summary>
/// Runs Basalt (Basalt / Basalt-Ada, <c>basalt serve PACK</c>): a native MoE inference engine
/// serving single-file <c>.basalt</c> packs through OpenAI- and Anthropic-compatible HTTP APIs.
/// It also mirrors llama.cpp's <c>/health</c>, <c>/props</c> and <c>/slots</c> endpoints, so the
/// router's health, capacity, context-usage and prefill-rate plumbing works the same way as for
/// llama.cpp. A <see cref="ModelPreset.ModelPath"/> is the pack file on the machine running the
/// server; the preset's typed context/sampling fields become server defaults and engine-specific
/// choices come from <see cref="BasaltPresetSettings"/>.
/// </summary>
public partial class BasaltProvider : ManagedServerProviderBase
{
    private readonly ILogger<BasaltProvider> _logger;
    private readonly LlamaCppPrefillRateTracker _prefillTracker = new();

    public BasaltProvider(ILogger<BasaltProvider> logger, IServiceScopeFactory scopeFactory)
        : base(logger, scopeFactory)
    {
        _logger = logger;
    }

    public override ServerEngine Engine => ServerEngine.Basalt;

    // Loading a large pack from NAS or local disk plus placing experts can take several minutes.
    protected override TimeSpan StartupTimeout => TimeSpan.FromMinutes(20);

    protected override TimeSpan RequestTimeout => TimeSpan.FromMinutes(30);

    protected override ServerLaunchSpec BuildLaunchSpec(ModelPreset preset)
    {
        if (string.IsNullOrWhiteSpace(InstallFolderPath))
            throw new InvalidOperationException("Basalt folder is not set — configure the server's Basalt folder.");

        var executable = AgentPaths.Combine(
            TargetIsWindows, InstallFolderPath, "bin", AgentPaths.Executable(TargetIsWindows, "basalt"));
        if (!IsRemote && !File.Exists(executable))
            throw new FileNotFoundException($"Basalt executable not found at: {executable}");

        if (string.IsNullOrWhiteSpace(preset.ModelPath))
            throw new InvalidOperationException("The preset has no model — set the path to a .basalt pack.");

        var args = BasaltPresetSettings.ServeArgs(preset, ListenAddress, Port);
        var environment = BasaltPresetSettings.EnvironmentOf(preset);

        _logger.LogInformation("Basalt launch: {Executable} {Args}", executable, string.Join(' ', args));
        return new ServerLaunchSpec(executable, args, InstallFolderPath, environment);
    }

    /// <summary>Basalt prints <c>[server] weights  loaded, ctx=..., images=...</c> once the pack is ready.</summary>
    protected override bool IsModelLoadedLine(string line) => LoadedLineRegex().IsMatch(line);

    /// <summary>Basalt prints <c>[server] ready    http://HOST:PORT/v1  openai+anthropic  stats ...</c>.</summary>
    protected override int? TryParseListeningPort(string line)
    {
        var match = ReadyLineRegex().Match(line);
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    protected override void OnRuntimeStateReset() => _prefillTracker.Reset();

    /// <summary>
    /// Keeps the inherited <c>/slots</c> refresh (whose parser understands Basalt's
    /// <c>prompt_tokens</c>/<c>prefill_done</c> rows) and derives the live prefill rate from the
    /// advancing <c>prefill_done</c> progress, like llama.cpp's slot-derived rate.
    /// </summary>
    public override async Task RefreshRuntimeUsageAsync(CancellationToken cancellationToken = default)
    {
        await base.RefreshRuntimeUsageAsync(cancellationToken);

        if (RuntimeUsage is not { PromptTokensProcessed: int processed } usage)
            return;

        bool busy = usage.BusySlots is int slots && slots > 0;
        double? rate = _prefillTracker.ObserveSlotProgress(processed, busy, DateTimeOffset.UtcNow);
        if (rate is double measured)
            UpdateRuntimeUsagePrefillSpeed(measured);
        else
            UpdateRuntimeUsagePrefillSpeed(_prefillTracker.LastRate);
    }

    /// <summary>
    /// Basalt's model name is the pack's own or the <c>--alias</c> this provider passes
    /// (<see cref="BasaltPresetSettings.ServedModelName"/>). Rewrite the routed request's model
    /// (including requests that arrived through a preset alias) so every call is accepted.
    /// </summary>
    protected override void PrepareChatRequestBody(Dictionary<string, JsonElement> body)
    {
        body["model"] = JsonSerializer.SerializeToElement(BasaltPresetSettings.ServedModelName);
    }

    protected override string PrepareRawRequestPayload(string endpoint, string payload)
    {
        try
        {
            if (JsonNode.Parse(payload) is JsonObject root)
            {
                root["model"] = BasaltPresetSettings.ServedModelName;
                return root.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // Not JSON: let Basalt answer it with its own error.
        }
        return payload;
    }

    [GeneratedRegex(@"^\s*\[server\]\s+ready\s+https?://\S+:(\d+)/")]
    private static partial Regex ReadyLineRegex();

    [GeneratedRegex(@"^\s*\[server\]\s+weights\s+loaded\b")]
    private static partial Regex LoadedLineRegex();
}
