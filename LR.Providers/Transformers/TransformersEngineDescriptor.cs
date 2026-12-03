using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Providers.Transformers;

/// <summary>
/// A Hugging Face Transformers checkpoint served by the small OpenAI-compatible Python wrapper
/// in <c>deploy/transformers-server/serve.py</c>. For custom architectures that have no GGUF or
/// vLLM implementation and need <c>trust_remote_code=True</c>.
/// </summary>
public class TransformersEngineDescriptor : IEngineDescriptor
{
    public ServerEngine Engine => ServerEngine.Transformers;

    public string DisplayName => "Transformers";

    public EngineModality Modality => EngineModality.Text;

    public string? PresetFormSection => "section-transformers";

    public Type ProviderType => typeof(TransformersProvider);

    public bool SupportsManagedBuilds => false;

    public bool SupportsRemoteAgents => true;

    public string InstallFolderLabel => "Transformers environment";

    public string InstallFolderHelp =>
        "A folder holding a Python virtual environment and serve.py (bin/python on Linux, Scripts\\python.exe on " +
        "Windows). Create it with deploy/transformers-server/install.sh (Linux, CPU torch) or " +
        "install-windows.ps1 (Windows, CUDA torch), then select it here.";

    public string InstallFolderPlaceholder => OperatingSystem.IsWindows() ? @"C:\ai-transformers" : "/home/marco/ai-transformers";

    public string ModelPathHelp =>
        "A local Hugging Face model folder on the main machine (config.json, model.safetensors and any " +
        "custom modeling code). Not a GGUF.";

    public string? ValidateInstallFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return $"The folder '{folderPath}' does not exist.";

        var python = OperatingSystem.IsWindows()
            ? Path.Combine(folderPath, "Scripts", "python.exe")
            : Path.Combine(folderPath, "bin", "python");
        if (!File.Exists(python))
            return $"'{folderPath}' has no Python environment at {python}. Run deploy/transformers-server/install.sh.";

        if (!File.Exists(Path.Combine(folderPath, "serve.py")))
            return $"'{folderPath}' has no serve.py. Run deploy/transformers-server/install.sh.";

        return null;
    }
}
