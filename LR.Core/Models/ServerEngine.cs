namespace LR.Core.Models;

/// <summary>
/// The server engine type used by a server instance.
/// This determines which inference server software is run (e.g., llama.cpp, Strata).
/// GPU backend selection (CUDA/Vulkan/SYCL) is determined by the build folder configured per-server.
/// Values are persisted — append new engines, never renumber. An engine is only offered in the UI
/// once it has an <see cref="LR.Core.Interfaces.IEngineDescriptor"/> registered.
/// </summary>
public enum ServerEngine
{
    LlamaCpp = 0,

    /// <summary>Reserved; no provider is implemented yet.</summary>
    Ollama = 1,

    /// <summary>Strata (github.com/Niko1221/Strata) — MoE-offloading engine with a Python HTTP frontend.</summary>
    Strata = 2,

    /// <summary>stable-diffusion.cpp (github.com/leejet/stable-diffusion.cpp) — image generation via <c>sd-server</c>.</summary>
    StableDiffusionCpp = 3,

    /// <summary>vLLM (github.com/vllm-project/vllm) — <c>vllm serve</c>, on Linux natively and on Windows through WSL.</summary>
    Vllm = 4,

    /// <summary>TensorFold (github.com/ashhart/TensorFold) — native <c>tensorfold-native serve</c>, CUDA on Linux and Metal on macOS.</summary>
    TensorFold = 5,

    /// <summary>
    /// Hugging Face Transformers through a small OpenAI-compatible Python server. For custom
    /// architectures that have no GGUF/vLLM implementation and must run with
    /// <c>trust_remote_code=True</c> (e.g. KLM 1.6). CPU by default; CUDA if the environment has it.
    /// </summary>
    Transformers = 6,

    /// <summary>
    /// Basalt (basalt / Basalt-Ada fork) — native C++/CUDA MoE engine serving single-file
    /// <c>.basalt</c> packs (Qwen4 NVFP4/GSQ-RCO, DeepSeek, Inkling, ...) with an OpenAI- and
    /// Anthropic-compatible HTTP API and llama.cpp-style <c>/props</c>/<c>/slots</c> endpoints.
    /// </summary>
    Basalt = 7,

    /// <summary>
    /// audio.cpp (github.com/0xShug0/audio.cpp) — native C++/CUDA audio inference server for
    /// music, speech, transcription and audio-to-audio models in self-contained GGUF packages.
    /// </summary>
    AudioCpp = 8,
}
