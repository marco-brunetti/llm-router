using System.Globalization;

namespace LR.Core.Services.EngineBuilds;

/// <summary>
/// TensorFold's XPU engine (Intel GPUs over Level Zero) on Windows, in a Docker Desktop image. The engine
/// opens Level Zero by its Linux name only, so it can't run natively on Windows; through WSL's GPU
/// passthrough (<c>/dev/dxg</c>) it serves Qwen3.8-27B on an Arc Pro B70 as it does on Linux.
/// <para>
/// The install folder holds the build context; the image lives in Docker.
/// </para>
/// </summary>
public static partial class TensorFoldDocker
{
    /// <summary>The image installs build. Fixed, so a server keeps working across an update of the install it's bound to.</summary>
    public const string ImageTag = "llm-router/tensorfold-xpu:managed";

    /// <summary>Tells a Docker install from an unpacked one by name alone, since the router can't look inside a folder on an agent.</summary>
    private const string FolderSuffix = "-xpu-docker";

    /// <summary>Where a preset's drafter folder on the host appears inside the container.</summary>
    public const string ContainerDrafterPath = "/drafter";

    /// <summary>The executable inside the image.</summary>
    public const string ContainerExecutable = "/opt/tensorfold/bin/tensorfold-native";

    public static bool IsDockerFolder(string? folder) =>
        !string.IsNullOrWhiteSpace(folder) && folder.TrimEnd('/', '\\').Split('/', '\\')[^1].EndsWith(FolderSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>True if the build context of an install is in <paramref name="folder"/> on this machine.</summary>
    public static bool IsInstall(string folder) => IsDockerFolder(folder) && File.Exists(Path.Combine(folder, "Dockerfile"));

    /// <summary>One container per server, named after its port so a leftover can be found again after a crash.</summary>
    public static string ContainerName(int port) => "llm-router-tensorfold-" + port.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The <c>docker</c> arguments that run a server in the foreground, so its output reaches the wrapper and its
    /// exit means the server's. Variables are passed by name, with their values in <c>docker</c>'s own environment.
    /// </summary>
    /// <param name="port">Published on the host, and what the server inside listens on.</param>
    /// <param name="listenAddress">The host address to publish on.</param>
    /// <param name="modelFolder">A host folder to mount at <see cref="DockerDesktop.ContainerModelPath"/>, or null.</param>
    /// <param name="environmentNames">Variables to pass into the container.</param>
    /// <param name="entrypoint">Null to run the image's <c>tensorfold-native</c>, or another program (the pull script's shell).</param>
    /// <param name="args">The arguments after the entrypoint.</param>
    /// <param name="drafterFolder">A host folder to mount at <see cref="ContainerDrafterPath"/> (a drafter from the library), or null.</param>
    public static List<string> RunArgs(int port, string listenAddress, string? modelFolder, IEnumerable<string> environmentNames, string? entrypoint, IEnumerable<string> args, string? drafterFolder = null)
    {
        var portText = port.ToString(CultureInfo.InvariantCulture);
        var run = new List<string>(DockerDesktop.Host)
        {
            "run", "--rm", "--name", ContainerName(port),
            "--publish", $"{listenAddress}:{portText}:{portText}",
            "--volume", $"{DockerDesktop.HuggingFaceVolume}:/hf-cache",
        };
        run.AddRange(DockerDesktop.GpuArgs);
        if (modelFolder is not null)
            run.AddRange(["--volume", $"{modelFolder}:{DockerDesktop.ContainerModelPath}:ro"]);
        if (drafterFolder is not null)
            run.AddRange(["--volume", $"{drafterFolder}:{ContainerDrafterPath}:ro"]);
        foreach (var name in environmentNames)
            run.AddRange(["--env", name]);
        if (entrypoint is not null)
            run.AddRange(["--entrypoint", entrypoint]);
        run.Add(ImageTag);
        run.AddRange(args);
        return run;
    }

    /// <summary>Removes a server's container. Killing the <c>docker</c> client doesn't: the container would keep the GPU and the port.</summary>
    public static List<string> StopArgs(int port) => [.. DockerDesktop.Host, "rm", "--force", ContainerName(port)];

    /// <summary>Removes the build context, and the image if nothing is using it. Downloaded models stay in their volume.</summary>
    public static async Task DeleteAsync(string installPath, CancellationToken ct = default)
    {
        if (Directory.Exists(installPath))
            Directory.Delete(installPath, recursive: true);
        try
        {
            await DockerDesktop.RunAsync("TensorFold", [.. DockerDesktop.Host, "image", "rm", ImageTag], null, ct);
        }
        catch (InvalidOperationException)
        {
            // Docker isn't there to ask: nothing more to remove.
        }
    }
}
