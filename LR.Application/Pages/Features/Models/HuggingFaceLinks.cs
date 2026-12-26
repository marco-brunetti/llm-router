using LR.Core.Models;

namespace LR.Application.Pages.Features.Models;

/// <summary>Links out to a model's Hugging Face repository page.</summary>
public static class HuggingFaceLinks
{
    public static string RepoUrl(string repoId, string? _ = null) => $"https://huggingface.co/{repoId}";

    public static string RepoUrl(string repoId, HfModelFormat _) => $"https://huggingface.co/{repoId}";
}
