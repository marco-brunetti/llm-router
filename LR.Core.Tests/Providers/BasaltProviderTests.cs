using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services.EngineBuilds;
using LR.Providers;
using LR.Providers.Basalt;

namespace LR.Core.Tests.Providers;

public sealed class BasaltProviderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-test-").FullName;
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().AddBackendEngines().BuildServiceProvider();

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class TestableBasaltProvider(ILogger<BasaltProvider> logger, IServiceScopeFactory scopeFactory)
        : BasaltProvider(logger, scopeFactory)
    {
        public ServerLaunchSpec Launch(ModelPreset preset, int port = 8123)
        {
            Port = port;
            return BuildLaunchSpec(preset);
        }

        public bool Loaded(string line) => IsModelLoadedLine(line);
        public int? PortOf(string line) => TryParseListeningPort(line);
        public Dictionary<string, JsonElement> Chat(string payload)
        {
            var body = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(payload)!;
            PrepareChatRequestBody(body);
            return body;
        }
        public string Raw(string payload) => PrepareRawRequestPayload("/v1/chat/completions", payload);
    }

    private TestableBasaltProvider Create(BackendConfigData config)
    {
        var provider = ActivatorUtilities.CreateInstance<TestableBasaltProvider>(_services);
        provider.Configure(config);
        return provider;
    }

    private void CreateInstall()
    {
        var bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "basalt.exe" : "basalt"), "");
    }

    private static ModelPreset Swift(params (string Key, string Value)[] settings) => new()
    {
        Name = "basalt-Swift-Qwen4-35B-A3B",
        ModelPath = @"C:\Users\Marco\.llama\models\Qwen\Qwen4\Swift\Swift-Qwen4-35B-A3B-NVFP4.basalt",
        ContextSize = 162000,
        Temperature = 1.0f,
        TopP = 0.95f,
        TopK = 20,
        MinP = 0f,
        PresencePenalty = 0f,
        RepeatPenalty = 1.0f,
        EngineSettings = settings.ToDictionary(s => s.Key, s => s.Value),
    };

    [Fact]
    public void Local_LaunchesBasaltWithThePackAliasContextAndSettings()
    {
        CreateInstall();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var launch = provider.Launch(Swift(
            (BasaltPresetSettings.Kv, "int8"),
            (BasaltPresetSettings.ReasoningEffort, "low")));

        Assert.Equal(Path.Combine(_root, "bin", OperatingSystem.IsWindows() ? "basalt.exe" : "basalt"), launch.ExecutablePath);
        Assert.Equal(_root, launch.WorkingDirectory);
        Assert.Equal("serve", launch.Arguments[0]);
        Assert.Equal(Swift().ModelPath, launch.Arguments[1]);
        Assert.Contains("--alias", launch.Arguments);
        Assert.Contains(BasaltPresetSettings.ServedModelName, launch.Arguments);
        Assert.Contains("--host", launch.Arguments);
        Assert.Contains("127.0.0.1", launch.Arguments);
        Assert.Contains("--port", launch.Arguments);
        Assert.Contains("8123", launch.Arguments);
        Assert.Contains("--max-context", launch.Arguments);
        Assert.Contains("162000", launch.Arguments);
        Assert.Contains("--kv", launch.Arguments);
        Assert.Contains("int8", launch.Arguments);
        Assert.Contains("--reasoning-effort", launch.Arguments);
        Assert.Contains("low", launch.Arguments);
        Assert.Contains("--request-lines", launch.Arguments);
        Assert.Contains("--health-loading", launch.Arguments);
        Assert.Contains("503", launch.Arguments);
    }

    [Fact]
    public void Remote_LaunchBindsAllInterfacesAndUsesWindowsExecutable()
    {
        var provider = Create(new BackendConfigData
        {
            InstallFolderPath = @"C:\inference-engines\basalt",
            AgentId = Guid.NewGuid(),
            RemoteHost = "192.168.50.2",
            RemoteIsWindows = true,
        });

        var launch = provider.Launch(Swift());

        Assert.Equal(@"C:\inference-engines\basalt\bin\basalt.exe", launch.ExecutablePath);
        Assert.Contains("--host", launch.Arguments);
        Assert.Contains("0.0.0.0", launch.Arguments);
    }

    [Fact]
    public void OptionalEngineSettings_MapToFlags()
    {
        CreateInstall();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var launch = provider.Launch(Swift(
            (BasaltPresetSettings.Kv, "nvfp4"),
            (BasaltPresetSettings.Drafter, "mtp"),
            (BasaltPresetSettings.Spec, "4"),
            (BasaltPresetSettings.PleIo, "ram"),
            (BasaltPresetSettings.Vision, "dynamic"),
            (BasaltPresetSettings.Gpu, "0"),
            (BasaltPresetSettings.MaxRunning, "2")));

        Assert.Contains("nvfp4", launch.Arguments);
        Assert.Contains("--drafter", launch.Arguments);
        Assert.Contains("mtp", launch.Arguments);
        Assert.Contains("--spec", launch.Arguments);
        Assert.Contains("4", launch.Arguments);
        Assert.Contains("--ple-io", launch.Arguments);
        Assert.Contains("ram", launch.Arguments);
        Assert.Contains("--vision", launch.Arguments);
        Assert.Contains("dynamic", launch.Arguments);
        Assert.Contains("--gpu", launch.Arguments);
        Assert.Contains("--max-running", launch.Arguments);
        Assert.Contains("2", launch.Arguments);
    }

    [Fact]
    public void SpecZero_DisablesDrafting()
    {
        CreateInstall();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var launch = provider.Launch(Swift((BasaltPresetSettings.Spec, "0")));

        var index = launch.Arguments.IndexOf("--spec");
        Assert.True(index >= 0);
        Assert.Equal("0", launch.Arguments[index + 1]);
    }

    [Fact]
    public void InvalidSetting_IsAClearError()
    {
        CreateInstall();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var kv = Assert.Throws<InvalidOperationException>(() => provider.Launch(Swift((BasaltPresetSettings.Kv, "int4"))));
        Assert.Contains("basalt.kv", kv.Message);

        var spec = Assert.Throws<InvalidOperationException>(() => provider.Launch(Swift((BasaltPresetSettings.Spec, "99x"))));
        Assert.Contains("basalt.spec", spec.Message);
    }

    [Fact]
    public void ExtraArguments_CannotOverrideRouterOwnedFlags()
    {
        CreateInstall();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var ex = Assert.Throws<InvalidOperationException>(
            () => provider.Launch(Swift((BasaltPresetSettings.ExtraArgs, "--port 9000"))));
        Assert.Contains("--port", ex.Message);
    }

    [Fact]
    public void Environment_IsPassedSeparately_AndProtectedVariablesAreRejected()
    {
        CreateInstall();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var launch = provider.Launch(Swift((BasaltPresetSettings.Environment, "CUDA_VISIBLE_DEVICES=0")));
        Assert.Equal("0", launch.Environment!["CUDA_VISIBLE_DEVICES"]);
        Assert.DoesNotContain(launch.Arguments, a => a.Contains("CUDA_VISIBLE_DEVICES"));

        var ex = Assert.Throws<InvalidOperationException>(
            () => provider.Launch(Swift((BasaltPresetSettings.Environment, "LD_PRELOAD=/tmp/x.so"))));
        Assert.Contains("LD_PRELOAD", ex.Message);
    }

    [Fact]
    public void MissingInstallOrPack_IsAClearError()
    {
        using var missing = Create(new BackendConfigData { InstallFolderPath = _root });
        Assert.Throws<FileNotFoundException>(() => missing.Launch(Swift()));

        CreateInstall();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });
        var noModel = Swift();
        noModel.ModelPath = "";
        Assert.Throws<InvalidOperationException>(() => provider.Launch(noModel));
    }

    [Fact]
    public void RequestModelIsRewrittenToTheServedAlias()
    {
        CreateInstall();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var chat = provider.Chat("""{"model":"basalt-Swift-Qwen4-35B-A3B","messages":[{"role":"user","content":"hi"}]}""");
        Assert.Equal(BasaltPresetSettings.ServedModelName, chat["model"].GetString());

        var raw = provider.Raw("""{"model":"some-alias","messages":[]}""");
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal(BasaltPresetSettings.ServedModelName, doc.RootElement.GetProperty("model").GetString());
    }

    [Theory]
    [InlineData("[server] weights  loaded, ctx=162000 images=off", true)]
    [InlineData("[server] weights  loaded", true)]
    [InlineData("[server] ready    http://127.0.0.1:18089/v1  openai+anthropic  stats http://127.0.0.1:18089/", false)]
    [InlineData("[server] planning weight allocation", false)]
    public void ReadinessLine_RecognisesTheLoadedMarker(string line, bool expected)
    {
        using var provider = Create(new BackendConfigData());
        Assert.Equal(expected, provider.Loaded(line));
    }

    [Theory]
    [InlineData("[server] ready    http://127.0.0.1:18089/v1  openai+anthropic  stats http://127.0.0.1:18089/", 18089)]
    [InlineData("[server] ready    http://0.0.0.0:8088/v1  openai+anthropic  stats http://0.0.0.0:8088/", 8088)]
    [InlineData("[server] weights  loaded, ctx=162000 images=off", null)]
    public void ReadyLine_GivesTheListeningPort(string line, int? expected)
    {
        using var provider = Create(new BackendConfigData());
        Assert.Equal(expected, provider.PortOf(line));
    }

    [Fact]
    public void Factory_CreatesTheProvider_AndTheDescriptorIsRegistered()
    {
        var factory = _services.GetRequiredService<IBackendProviderFactory>();
        var catalog = _services.GetRequiredService<IEngineCatalog>();

        Assert.IsType<BasaltProvider>(factory.Create(ServerEngine.Basalt));
        var descriptor = catalog.Get(ServerEngine.Basalt)!;
        Assert.Equal("Basalt", descriptor.DisplayName);
        Assert.Equal("section-basalt", descriptor.PresetFormSection);
        Assert.Equal(EngineModality.Text, descriptor.Modality);
        Assert.True(descriptor.SupportsRemoteAgents);
        Assert.False(descriptor.SupportsManagedBuilds);
    }

    [Fact]
    public void Descriptor_ValidatesTheFolder()
    {
        var descriptor = _services.GetRequiredService<IEngineCatalog>().Get(ServerEngine.Basalt)!;

        Assert.Contains("does not exist", descriptor.ValidateInstallFolder(Path.Combine(_root, "nope")));
        Assert.Contains("bin", descriptor.ValidateInstallFolder(_root));

        CreateInstall();
        Assert.Null(descriptor.ValidateInstallFolder(_root));
    }
}
