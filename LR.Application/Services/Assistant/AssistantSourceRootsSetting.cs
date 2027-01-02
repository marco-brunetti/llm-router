namespace LR.Application.Services.Assistant;

/// <summary>Validation/normalization for the admin-editable <c>Assistant:SourceRoots</c> setting.</summary>
public static class AssistantSourceRootsSetting
{
    public const int MaxLength = 4000;

    public static bool TryNormalize(string? raw, out string normalized, out string? error)
    {
        normalized = (raw ?? string.Empty).Trim();
        error = null;
        if (normalized.Length > MaxLength)
        {
            error = $"Source roots must be {MaxLength} characters or fewer.";
            return false;
        }
        foreach (var ch in normalized)
        {
            if (char.IsControl(ch))
            {
                error = "Source roots cannot contain control characters or newlines.";
                return false;
            }
        }
        return true;
    }
}
