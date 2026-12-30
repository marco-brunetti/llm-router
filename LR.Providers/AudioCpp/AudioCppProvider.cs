using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using LR.Core.Agents;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services.EngineBuilds;

namespace LR.Providers.AudioCpp;

/// <summary>
/// Runs audio.cpp's <c>audiocpp_server</c> for one model at a time: music/song generation,
/// text-to-speech, transcription, voice cloning/conversion and generic audio tasks. The server
/// exposes OpenAI audio endpoints plus generic <c>/v1/tasks/run</c> and <c>/v1/tasks/stream</c>.
/// </summary>
public partial class AudioCppProvider : ManagedServerProviderBase
{
    private readonly ILogger<AudioCppProvider> _logger;

    public AudioCppProvider(ILogger<AudioCppProvider> logger, IServiceScopeFactory scopeFactory)
        : base(logger, scopeFactory)
    {
        _logger = logger;
    }

    public override ServerEngine Engine => ServerEngine.AudioCpp;

    public static string ServerExecutableName => AgentPaths.Executable(OperatingSystem.IsWindows(), "audiocpp_server");

    protected override TimeSpan StartupTimeout => TimeSpan.FromMinutes(10);

    protected override TimeSpan RequestTimeout => TimeSpan.FromMinutes(30);

    protected override bool HasLlamaServerEndpoints => false;

    protected override string HealthCheckPath => "/health";

    public override int? MaxConcurrentRequests => 1;

    protected override ServerLaunchSpec BuildLaunchSpec(ModelPreset preset)
    {
        if (string.IsNullOrWhiteSpace(InstallFolderPath))
            throw new InvalidOperationException("audio.cpp folder is not set — configure the server's install folder.");

        var executable = AgentPaths.Combine(
            TargetIsWindows, InstallFolderPath, AgentPaths.Executable(TargetIsWindows, "audiocpp_server"));
        if (!IsRemote && !File.Exists(executable))
            throw new FileNotFoundException($"audio.cpp executable not found at: {executable}");

        var args = AudioPresetSettings.ServeArgs(preset, ListenAddress, Port);
        var environment = AudioPresetSettings.EnvironmentOf(preset);
        _logger.LogInformation("audio.cpp launch: {Executable} {Args}", executable, string.Join(' ', args));
        return new ServerLaunchSpec(executable, args, InstallFolderPath, environment);
    }

    // audiocpp_server logs a "listening" line before lazy loading; eager CLI startup loads the
    // model before serving requests. Treat the health endpoint as readiness once launched.
    protected override bool ReadyWhenHealthy => true;

    protected override bool IsModelLoadedLine(string line) => ListeningLineRegex().IsMatch(line);

    protected override int? TryParseListeningPort(string line)
    {
        var match = ListeningLineRegex().Match(line);
        return match.Success ? int.Parse(match.Groups[1].Value) : null;
    }

    /// <summary>Server URL of the managed backend, for the gateway/playground.</summary>
    public string? BackendUrl => BackendBaseUrl;

    /// <summary>
    /// Sends a request directly to the audio.cpp backend with the routed model alias. Content can be
    /// JSON, multipart or null. The caller owns/disposes the returned response.
    /// </summary>
    public async Task<HttpResponseMessage> SendBackendAsync(
        HttpMethod method, string path, HttpContent? content = null, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(method, path);
        request.Content = content;
        return await BackendHttpClient.SendAsync(request, completion, cancellationToken);
    }

    public Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string path, string json, CancellationToken cancellationToken = default) =>
        SendBackendAsync(method, path, new StringContent(RewriteJsonModel(json), Encoding.UTF8, "application/json"),
            HttpCompletionOption.ResponseContentRead, cancellationToken);

    public Task<HttpResponseMessage> SendJsonStreamAsync(HttpMethod method, string path, string json, CancellationToken cancellationToken = default) =>
        SendBackendAsync(method, path, new StringContent(RewriteJsonModel(json), Encoding.UTF8, "application/json"),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);

    /// <summary>Rewrites <c>model</c> to the router-controlled alias for JSON task/speech payloads.</summary>
    public static string RewriteJsonModel(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is JsonObject root)
            {
                root["model"] = AudioPresetSettings.ServedModelName;
                return root.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // Let the backend report malformed JSON.
        }
        return json;
    }

    /// <summary>Parses an audio.cpp error body into a concise message.</summary>
    public static string? AudioError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            if (JsonNode.Parse(body) is JsonObject root)
            {
                if (root["error"] is JsonObject err)
                {
                    if (err["message"] is JsonValue mv && mv.TryGetValue<string>(out var msg)) return msg;
                    if (err["type"] is JsonValue tv && tv.TryGetValue<string>(out var type)) return type;
                }
                if (root["error"] is JsonValue ev && ev.TryGetValue<string>(out var es)) return es;
            }
        }
        catch (JsonException) { }
        return body.Length > 500 ? body[..500] : body;
    }

    [GeneratedRegex(@"listening.*?https?://[^\s:]+:(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ListeningLineRegex();
}
