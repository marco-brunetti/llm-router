using System.Diagnostics;
using System.Globalization;

using LR.Core.Agents;

namespace LR.Agent;

/// <summary>
/// Cleanly takes this node offline before it connects to a different router: cancels active jobs,
/// stops every wrapper/backend, and reports what was released (including GPU memory observation).
/// </summary>
public sealed class AgentOffboardingService
{
    private readonly JobRunner _jobs;
    private readonly WrapperRelay _relay;
    private readonly ILogger<AgentOffboardingService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AgentOffboardingService(JobRunner jobs, WrapperRelay relay, ILogger<AgentOffboardingService> logger)
    {
        _jobs = jobs;
        _relay = relay;
        _logger = logger;
    }

    public async Task<AgentWorkloadSummary> SnapshotWorkloadAsync(CancellationToken ct = default)
    {
        var wrappers = _relay.Snapshot();
        return new AgentWorkloadSummary
        {
            RunningServers = wrappers.Count(w => w.ServerRunning),
            Wrappers = wrappers.Count,
            ActiveJobs = _jobs.ActiveJobCount,
            GpuMemoryUsedBytes = await ReadGpuUsedMbAsync(ct) is { } mb ? mb * 1024 * 1024 : null,
        };
    }

    public async Task<AgentCleanupSummary> OffboardAsync(string reason, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _logger.LogWarning("Offboarding node: {Reason}", reason);
            var gpuBefore = await ReadGpuUsedMbAsync(ct);
            var jobs = await _jobs.CancelAllAsync(TimeSpan.FromSeconds(20), ct);
            var (servers, wrappers, forced) = await _relay.StopAllAsync(TimeSpan.FromSeconds(25), ct);

            // Give the driver a moment to release allocations after our processes exit.
            if (gpuBefore is not null)
                await Task.Delay(TimeSpan.FromMilliseconds(750), ct);
            var gpuAfter = await ReadGpuUsedMbAsync(CancellationToken.None);

            var summary = new AgentCleanupSummary
            {
                ServersStopped = servers,
                WrappersStopped = wrappers,
                JobsCancelled = jobs,
                ProcessesForcedKilled = forced,
                GpuChecked = gpuBefore is not null || gpuAfter is not null,
                GpuMemoryUsedBeforeMb = gpuBefore,
                GpuMemoryUsedAfterMb = gpuAfter,
                CompletedAtUtc = DateTime.UtcNow,
            };
            _logger.LogWarning("Offboarding complete: {Summary}", summary.ToDisplayString());
            return summary;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops local model servers/wrappers and verifies GPU release without cancelling unrelated
    /// background jobs. Used by the offline watchdog when the main has been unreachable too long.
    /// </summary>
    public async Task<AgentCleanupSummary> UnloadModelsAsync(string reason, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _logger.LogWarning("Unloading local models: {Reason}", reason);
            var gpuBefore = await ReadGpuUsedMbAsync(ct);
            var (servers, wrappers, forced) = await _relay.StopAllAsync(TimeSpan.FromSeconds(25), ct);
            if (gpuBefore is not null)
                await Task.Delay(TimeSpan.FromMilliseconds(750), ct);
            var gpuAfter = await ReadGpuUsedMbAsync(CancellationToken.None);
            var summary = new AgentCleanupSummary
            {
                ServersStopped = servers,
                WrappersStopped = wrappers,
                JobsCancelled = 0,
                ProcessesForcedKilled = forced,
                GpuChecked = gpuBefore is not null || gpuAfter is not null,
                GpuMemoryUsedBeforeMb = gpuBefore,
                GpuMemoryUsedAfterMb = gpuAfter,
                CompletedAtUtc = DateTime.UtcNow,
            };
            _logger.LogWarning("Local model unload complete: {Summary}", summary.ToDisplayString());
            return summary;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Total GPU memory currently used across NVIDIA GPUs, in MB; null when nvidia-smi is unavailable.</summary>
    private static async Task<long?> ReadGpuUsedMbAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=memory.used --format=csv,noheader,nounits",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
            if (process is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var text = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) return null;
            long total = 0;
            var found = false;
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (long.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb))
                {
                    total += mb;
                    found = true;
                }
            }
            return found ? total : null;
        }
        catch
        {
            return null;
        }
    }
}
