namespace LR.Core.Services;

/// <summary>
/// Thrown when a server start/restart is refused by the memory admission guard
/// (<see cref="Models.GatewaySettings.MemoryGuardMode"/> = <c>Enforce</c>) because the device-VRAM
/// or host-RAM budget would be exceeded even after evicting idle servers.
/// </summary>
public sealed class MemoryBudgetExceededException : InvalidOperationException
{
    public const string Code = "memory_group_insufficient";

    public MemoryBudgetExceededException(string message) : base(message)
    {
    }

    public MemoryBudgetExceededException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
