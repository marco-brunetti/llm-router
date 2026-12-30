using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services.EngineBuilds;

namespace LR.Providers.AudioCpp;

public class AudioCppEngineDescriptor : IEngineDescriptor
{
    public ServerEngine Engine => ServerEngine.AudioCpp;

    public string DisplayName => "audio.cpp";

    public EngineModality Modality => EngineModality.Audio;

    public string? PresetFormSection => "section-audio";

    public Type ProviderType => typeof(AudioCppProvider);

    public bool SupportsManagedBuilds => false;

    public bool SupportsRemoteAgents => true;

    public string InstallFolderLabel => "audio.cpp Folder Path";

    public string InstallFolderHelp =>
        "Path to the audio.cpp release folder on the machine that runs the server — it must contain " +
        "audiocpp_server.exe (Windows) or audiocpp_server (Linux), plus the matching CUDA runtime DLLs/shared libraries.";

    public string InstallFolderPlaceholder => @"C:\inference-engines\audio-cpp";

    public string ModelPathHelp =>
        "Path to an audio.cpp GGUF package (self-contained music, TTS, ASR or voice model), for example " +
        @"N:\.llama\models\audio\ACE-Music-V1-Flash\ace-music-v1-flash-q4_0.gguf.";

    public string? ValidateInstallFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return $"The folder '{folderPath}' does not exist.";

        var exe = Path.Combine(folderPath, AudioCppProvider.ServerExecutableName);
        if (!File.Exists(exe))
            return $"'{folderPath}' doesn't contain {AudioCppProvider.ServerExecutableName}.";

        return null;
    }
}
