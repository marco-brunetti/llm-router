namespace LR.Core.Models;

/// <summary>
/// How a preset is admitted onto its server's device.
/// </summary>
public enum ModelAdmissionClass
{
    /// <summary>Expected to fit in VRAM; eligible for normal routing and prewarm.</summary>
    Resident = 0,

    /// <summary>
    /// Weights/KV may spill to host RAM. Admitted against host memory, eligible for exact-name
    /// requests, but not prewarmed.
    /// </summary>
    Offload = 1,

    /// <summary>
    /// Not started automatically. The user must start it explicitly (dashboard) before requests
    /// can use it.
    /// </summary>
    Batch = 2,

    /// <summary>
    /// Like <see cref="Offload"/> (eligible for exact-name requests, no prewarm), but a start
    /// that does not fit its memory group is refused instead of being allowed with a warning.
    /// Other replicas of the same model name can still serve the request.
    /// </summary>
    StrictOffload = 3
}
