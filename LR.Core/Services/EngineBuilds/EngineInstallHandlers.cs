using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services.EngineBuilds;

/// <summary>llama.cpp builds: a folder holding <c>llama-server</c>.</summary>
public sealed class LlamaCppInstallHandler : IEngineInstallHandler
{
    public ServerEngine Engine => ServerEngine.LlamaCpp;

    public bool IsInstallPresent(string installPath) =>
        File.Exists(Path.Combine(installPath, "llama-server.exe")) ||
        File.Exists(Path.Combine(installPath, "llama-server"));

    public bool IsReady(string installPath) => IsInstallPresent(installPath);

    public void RefreshFromDisk(EngineBuild build) { }
}

/// <summary>stable-diffusion.cpp builds: a folder holding <c>sd-server</c>.</summary>
public sealed class SdCppInstallHandler : IEngineInstallHandler
{
    public ServerEngine Engine => ServerEngine.StableDiffusionCpp;

    public bool IsInstallPresent(string installPath) =>
        File.Exists(Path.Combine(installPath, "sd-server.exe")) ||
        File.Exists(Path.Combine(installPath, "sd-server"));

    public bool IsReady(string installPath) => IsInstallPresent(installPath);

    public void RefreshFromDisk(EngineBuild build) { }
}

/// <summary>
/// TensorFold installs: an unpacked release (<c>bin/tensorfold-native</c> beside <c>lib/</c>), or a folder
/// holding a build from source.
/// </summary>
public sealed class TensorFoldInstallHandler : IEngineInstallHandler
{
    public ServerEngine Engine => ServerEngine.TensorFold;

    public bool IsInstallPresent(string installPath) => TensorFoldLayout.IsInstall(installPath) || TensorFoldDocker.IsInstall(installPath);

    public bool IsReady(string installPath) => IsInstallPresent(installPath);

    public void RefreshFromDisk(EngineBuild build) { }
}

/// <summary>vLLM installs: a venv holding <c>vllm</c> (in WSL on Windows).</summary>
public sealed class VllmInstallHandler : IEngineInstallHandler
{
    public ServerEngine Engine => ServerEngine.Vllm;

    public bool IsInstallPresent(string installPath) => VllmLayout.IsInstall(installPath);

    public bool IsReady(string installPath) => IsInstallPresent(installPath);

    public void RefreshFromDisk(EngineBuild build) { }
}

/// <summary>
/// Strata checkouts: a release install (<see cref="EngineBuildSource.OfficialRelease"/>, pinned to a
/// tag) or a checkout following the branch. Only ready once Strata's setup has run there (its
/// <c>.venv</c> and a model config exist).
/// </summary>
public sealed class StrataInstallHandler : IEngineInstallHandler
{
    public ServerEngine Engine => ServerEngine.Strata;

    public bool IsInstallPresent(string installPath) => StrataLayout.IsCheckout(installPath);

    public bool IsReady(string installPath) => StrataLayout.IsSetUp(installPath);

    public void RefreshFromDisk(EngineBuild build)
    {
        // A release install's version is the tag it's checked out at, set when it was installed/updated.
        if (build.Source != EngineBuildSource.OfficialRelease && StrataLayout.ReadSourceVersion(build.InstallPath) is { } version)
            build.VersionTag = "v" + version;
        build.BackendType = StrataInstallInfo.DetectBackend(build.InstallPath);
    }
}

/// <summary>Helpers for reading a Strata checkout into an <see cref="EngineBuild"/> row.</summary>
public static class StrataInstallInfo
{
    /// <summary>AMD (HIP) for an installed HIP engine, else CUDA — Strata's default.</summary>
    public static BackendType DetectBackend(string checkout) =>
        StrataLayout.InstalledEngine(checkout) == StrataEngineVariant.Hip ? BackendType.Hip : BackendType.Cuda;
}
