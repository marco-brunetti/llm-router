namespace LR.Core.Models;

/// <summary>
/// A single node telemetry data point returned by <c>INodeTelemetryService</c> queries.
/// </summary>
public sealed class NodeTelemetryPoint
{
    public DateTimeOffset Timestamp { get; set; }
    public double? CpuPercent { get; set; }
    public double? CpuTemperatureC { get; set; }
    public long? MemoryUsedBytes { get; set; }
    public long? MemoryTotalBytes { get; set; }
    public int GpuCount { get; set; }
    public string? GpuName { get; set; }
    public double? GpuUtilizationPercent { get; set; }
    public double? GpuTemperatureC { get; set; }
    public long? GpuMemoryUsedBytes { get; set; }
    public long? GpuMemoryTotalBytes { get; set; }
    public long? GpuMemoryFreeBytes { get; set; }
    public double? GpuPowerWatts { get; set; }
    public double? GpuPowerLimitWatts { get; set; }
    public double? GpuSmClockMhz { get; set; }
    public double? GpuMemClockMhz { get; set; }
    public string? GpuPstate { get; set; }
    public string? GpuThrottleReasons { get; set; }
    public double? CpuPackageWatts { get; set; }
}
