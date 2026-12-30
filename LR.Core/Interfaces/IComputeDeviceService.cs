using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// Detects AI-compute-capable devices (GPUs) and their SYCL/display state for the SYCL keep-alive.
/// </summary>
public interface IComputeDeviceService
{
    Task<IReadOnlyList<ComputeDevice>> GetDevicesAsync(CancellationToken ct = default);
}
