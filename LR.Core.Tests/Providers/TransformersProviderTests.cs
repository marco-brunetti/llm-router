using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.EngineBuilds;
using LR.Providers;
using LR.Providers.Transformers;

namespace LR.Core.Tests.Providers;

public sealed class TransformersProviderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("transformers-test-").FullName;
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().AddBackendEngines().BuildServiceProvider();

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class TestableTransformersProvider(ILogger<TransformersProvider> logger, IServiceScopeFactory scopeFactory)
        : TransformersProvider(logger, scopeFactory)
    {
        public ServerLaunchSpec Launch(ModelPreset preset, int port = 8123)
        {
            Port = port;
            return BuildLaunchSpec(preset);
        }

        public bool ProbesHealth => ReadyWhenHealthy;
        public bool LlamaEndpoints => HasLlamaServerEndpoints;
    }

    private TestableTransformersProvider Create(BackendConfigData config)
    {
        var provider = ActivatorUtilities.CreateInstance<TestableTransformersProvider>(_services);
        provider.Configure(config);
        return provider;
    }

    private void CreateEnvironment()
    {
        var python = OperatingSystem.IsWindows()
            ? Path.Combine(_root, "Scripts", "python.exe")
            : Path.Combine(_root, "bin", "python");
        Directory.CreateDirectory(Path.GetDirectoryName(python)!);
        File.WriteAllText(python, "");
        File.WriteAllText(Path.Combine(_root, "serve.py"), "");
    }

    private static ModelPreset Klm() => new()
    {
        Name = "KLM-1.6-Chat",
        ModelPath = "/models/KLM-1.6-Chat",
        ContextSize = 32768,
        PredictN = 4096,
        Temperature = 0.7f,
        TopP = 0.9f,
        EngineSettings = new()
        {
            [TransformersPresetSettings.Device] = "cpu",
            [TransformersPresetSettings.Dtype] = "float32",
            [TransformersPresetSettings.EnableThinking] = "true",
            [TransformersPresetSettings.TrustRemoteCode] = "true",
        },
    };

    [Fact]
    public void Local_LaunchesTheVenv_OnLoopback_WithThePresetSettings()
    {
        CreateEnvironment();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var launch = provider.Launch(Klm());

        Assert.Equal(Path.Combine(_root, OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python"), launch.ExecutablePath);
        Assert.Equal(Path.Combine(_root, "serve.py"), launch.Arguments[0]);
        Assert.Equal(_root, launch.WorkingDirectory);
        Assert.Contains("--model", launch.Arguments);
        Assert.Contains("KLM-1.6-Chat", launch.Arguments);
        Assert.Contains("--host", launch.Arguments);
        Assert.Contains("127.0.0.1", launch.Arguments);
        Assert.Contains("--port", launch.Arguments);
        Assert.Contains("8123", launch.Arguments);
        Assert.Contains("--ctx", launch.Arguments);
        Assert.Contains("32768", launch.Arguments);
        Assert.Contains("--max-new-tokens", launch.Arguments);
        Assert.Contains("4096", launch.Arguments);
        Assert.Contains("--device", launch.Arguments);
        Assert.Contains("cpu", launch.Arguments);
        Assert.Contains("--dtype", launch.Arguments);
        Assert.Contains("float32", launch.Arguments);
        Assert.Contains("--enable-thinking", launch.Arguments);
        Assert.Contains("--trust-remote-code", launch.Arguments);
    }

    [Fact]
    public void Defaults_AreAutoFloat32ThinkingOn_AndA4096Context()
    {
        CreateEnvironment();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var launch = provider.Launch(new ModelPreset
        {
            Name = "custom",
            ModelPath = "/models/custom",
            ContextSize = 4096,
        });

        Assert.Contains("4096", launch.Arguments);
        Assert.Contains("auto", launch.Arguments);
        Assert.Contains("float32", launch.Arguments);
        Assert.Contains("--enable-thinking", launch.Arguments);
        Assert.Contains("--trust-remote-code", launch.Arguments);
        Assert.DoesNotContain("--max-new-tokens", launch.Arguments);
        Assert.DoesNotContain("--temperature", launch.Arguments);
    }

    [Fact]
    public void InvalidDevice_IsAClearError()
    {
        CreateEnvironment();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var preset = Klm();
        preset.EngineSettings[TransformersPresetSettings.Device] = "tpu";

        var ex = Assert.Throws<InvalidOperationException>(() => provider.Launch(preset));
        Assert.Contains("device", ex.Message);
    }

    [Fact]
    public void ExtraArguments_CannotOverrideRouterOwnedFlags()
    {
        CreateEnvironment();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var preset = Klm();
        preset.EngineSettings[TransformersPresetSettings.ExtraArgs] = "--port 9000";

        var ex = Assert.Throws<InvalidOperationException>(() => provider.Launch(preset));
        Assert.Contains("--port", ex.Message);
    }

    [Fact]
    public void SystemPromptAddendum_IsPassedAsOneArgument_AndIsEmptyByDefault()
    {
        CreateEnvironment();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var plain = provider.Launch(Klm()).Arguments;
        Assert.DoesNotContain("--system-prompt-addendum", plain);

        var preset = Klm();
        const string addendum = "Paths in tool arguments are relative to the workspace root.\nSecond line with \"quotes\".";
        preset.EngineSettings[TransformersPresetSettings.SystemPromptAddendum] = addendum;

        var arguments = provider.Launch(preset).Arguments;
        var index = arguments.IndexOf("--system-prompt-addendum");
        Assert.True(index > 0);
        Assert.Equal(addendum, arguments[index + 1]);
    }

    [Fact]
    public void Environment_StaysOutOfTheArguments()
    {
        CreateEnvironment();
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        var preset = Klm();
        preset.EngineSettings[TransformersPresetSettings.Environment] = "HF_HOME=/tmp/hf";

        var launch = provider.Launch(preset);

        Assert.Equal("/tmp/hf", launch.Environment!["HF_HOME"]);
        Assert.DoesNotContain(launch.Arguments, argument => argument.Contains("HF_HOME"));
    }

    [Fact]
    public void MissingInstall_IsAClearError()
    {
        using var provider = Create(new BackendConfigData { InstallFolderPath = _root });

        Assert.Throws<FileNotFoundException>(() => provider.Launch(Klm()));
    }

    [Fact]
    public void NoInstallFolder_IsAClearError()
    {
        using var provider = Create(new BackendConfigData());

        Assert.Throws<InvalidOperationException>(() => provider.Launch(Klm()));
    }

    [Fact]
    public void Readiness_ComesFromHealth_AndLlamaEndpointsAreSkipped()
    {
        using var provider = Create(new BackendConfigData());

        Assert.True(provider.ProbesHealth);
        Assert.False(provider.LlamaEndpoints);
        Assert.Equal(1, provider.MaxConcurrentRequests);
    }

    [Fact]
    public void Factory_CreatesTheProvider_AndTheDescriptorIsRegistered()
    {
        var factory = _services.GetRequiredService<IBackendProviderFactory>();
        var catalog = _services.GetRequiredService<IEngineCatalog>();

        Assert.IsType<TransformersProvider>(factory.Create(ServerEngine.Transformers));
        var descriptor = catalog.Get(ServerEngine.Transformers)!;
        Assert.Equal("section-transformers", descriptor.PresetFormSection);
        Assert.True(descriptor.SupportsRemoteAgents);
        Assert.False(descriptor.SupportsManagedBuilds);
        Assert.Equal(EngineModality.Text, descriptor.Modality);
    }

    [Fact]
    public void Remote_LaunchUsesTheWindowsEnvironmentLayout()
    {
        var provider = Create(new BackendConfigData
        {
            InstallFolderPath = @"C:\ai-transformers",
            AgentId = Guid.NewGuid(),
            RemoteIsWindows = true,
        });

        var launch = provider.Launch(Klm());

        Assert.Equal(@"C:\ai-transformers\Scripts\python.exe", launch.ExecutablePath);
        Assert.Equal(@"C:\ai-transformers\serve.py", launch.Arguments[0]);
        Assert.Contains("--host", launch.Arguments);
        Assert.Contains("0.0.0.0", launch.Arguments);
    }

    [Fact]
    public void Descriptor_ValidatesTheFolder()
    {
        var descriptor = _services.GetRequiredService<IEngineCatalog>().Get(ServerEngine.Transformers)!;

        Assert.Contains("does not exist", descriptor.ValidateInstallFolder(Path.Combine(_root, "nope")));
        Assert.Contains("Python environment", descriptor.ValidateInstallFolder(_root));

        CreateEnvironment();
        Assert.Null(descriptor.ValidateInstallFolder(_root));
    }

    [Fact]
    public void Estimator_UsesTheTransformersDefault()
    {
        long bytes = PresetMemoryEstimator.EstimateBytes(new ModelPreset(), null, _ => null, ServerEngine.Transformers);

        Assert.Equal(2048L * 1024 * 1024, bytes);
    }
}
