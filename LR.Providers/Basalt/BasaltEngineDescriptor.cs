using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Providers.Basalt;

public class BasaltEngineDescriptor : IEngineDescriptor
{
    public ServerEngine Engine => ServerEngine.Basalt;

    public string DisplayName => "Basalt";

    public EngineModality Modality => EngineModality.Text;

    public string? PresetFormSection => "section-basalt";

    public Type ProviderType => typeof(BasaltProvider);

    public bool SupportsManagedBuilds => false;

    public bool SupportsRemoteAgents => true;

    public string InstallFolderLabel => "Basalt Folder Path";

    public string InstallFolderHelp =>
        "Path to your Basalt install on the machine that runs the server — the folder containing bin\\basalt.exe " +
        "(Windows) or bin/basalt (Linux), serve\\ and data\\. Basalt-Ada packages for Windows are unpacked from the " +
        "release archive; installs are not managed from the Engines page yet.";

    public string InstallFolderPlaceholder => @"C:\inference-engines\basalt";

    public string ModelPathHelp =>
        "Path to a single-file .basalt pack on the machine that runs the server (for example a Qwen4 NVFP4 or " +
        "GSQ-RCO pack). Unlike llama.cpp this is not a GGUF; models of this engine are entered manually.";

    public string? ValidateInstallFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return $"The folder '{folderPath}' does not exist.";

        var executable = Path.Combine(folderPath, "bin", OperatingSystem.IsWindows() ? "basalt.exe" : "basalt");
        if (!File.Exists(executable))
            return $"'{folderPath}' doesn't look like a Basalt install (no {Path.Combine("bin", OperatingSystem.IsWindows() ? "basalt.exe" : "basalt")}).";

        return null;
    }
}
