using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using LR.Core.Agents;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services.EngineBuilds;

namespace LR.Providers.Transformers;

/// <summary>
/// Runs a Hugging Face Transformers checkpoint through a small OpenAI-compatible Python server.
/// Readiness is <c>/health</c> (the wrapper only starts listening after the model loads), so no
/// output-line marker is needed. The engine is local-only for now.
/// </summary>
public class TransformersProvider : ManagedServerProviderBase
{
    private readonly ILogger<TransformersProvider> _logger;

    public TransformersProvider(ILogger<TransformersProvider> logger, IServiceScopeFactory scopeFactory)
        : base(logger, scopeFactory)
    {
        _logger = logger;
    }

    public override ServerEngine Engine => ServerEngine.Transformers;

    protected override TimeSpan StartupTimeout => TimeSpan.FromMinutes(10);

    protected override TimeSpan RequestTimeout => TimeSpan.FromMinutes(30);

    protected override bool HasLlamaServerEndpoints => false;

    protected override bool ReadyWhenHealthy => true;

    public override int? MaxConcurrentRequests
    {
        get
        {
            if (ServerInstance?.ActivePresetId is not Guid presetId)
                return 1;
            try
            {
                using var scope = ScopeFactory.CreateScope();
                var preset = scope.ServiceProvider.GetService<IPresetManager>()?.GetById(presetId);
                return (preset is null ? null : TransformersPresetSettings.MaxConcurrentOf(preset)) ?? 1;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not read the concurrency limit of preset {PresetId}", presetId);
                return 1;
            }
        }
    }

    protected override ServerLaunchSpec BuildLaunchSpec(ModelPreset preset)
    {
        if (string.IsNullOrWhiteSpace(InstallFolderPath))
            throw new InvalidOperationException(
                "Transformers' environment folder is not set — select the venv created by deploy/transformers-server/install.sh.");
        if (string.IsNullOrWhiteSpace(preset.ModelPath))
            throw new InvalidOperationException("The preset has no model folder.");

        // Built with the target's separator so a Linux router can describe a Windows agent's paths.
        var python = AgentPaths.Combine(TargetIsWindows, InstallFolderPath, AgentPaths.Executable(TargetIsWindows, TargetIsWindows ? "Scripts/python" : "bin/python"));
        var serve = AgentPaths.Combine(TargetIsWindows, InstallFolderPath, "serve.py");

        if (!IsRemote)
        {
            if (!File.Exists(python))
                throw new FileNotFoundException($"Transformers Python was not found at {python}.");
            if (!File.Exists(serve))
                throw new FileNotFoundException($"Transformers serve.py was not found at {serve}.");
        }

        var args = new List<string> { serve };
        args.AddRange(TransformersPresetSettings.ServeArgs(preset, ListenAddress, Port));
        var environment = TransformersPresetSettings.EnvironmentOf(preset);

        _logger.LogInformation(
            "Transformers launch: {Python} {Args}",
            python,
            string.Join(' ', TransformersPresetSettings.ServeArgs(preset, ListenAddress, Port)));

        return new ServerLaunchSpec(python, args, InstallFolderPath, environment);
    }

    protected override bool IsModelLoadedLine(string line) => false;

    protected override int? TryParseListeningPort(string line) => null;

    protected override void OnOutputLine(string line)
    {
        // The wrapper prints a simple readiness line before it serves. Readiness still comes from
        // /health; this only makes the server log easier to follow.
        if (line.Contains("KLM server listening", StringComparison.OrdinalIgnoreCase))
            _logger.LogInformation("{Line}", line);
    }

    /// <summary>
    /// The wrapper has no llama.cpp <c>/props</c>. Context and sampling come from the preset; the
    /// gateway does not need a runtime props read for this engine.
    /// </summary>
    protected override Task<LlamaServerProps?> ReadServerPropsAsync(HttpClient httpClient, CancellationToken cancellationToken)
        => Task.FromResult<LlamaServerProps?>(null);
}
