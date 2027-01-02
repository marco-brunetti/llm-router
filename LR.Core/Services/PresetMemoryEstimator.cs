using LR.Core.Models;
using LR.Core.Services.EngineBuilds;

namespace LR.Core.Services;

/// <summary>
/// The split host-RAM / device-VRAM memory estimate for a loaded preset.
/// </summary>
public sealed record PresetMemoryEstimate(
    long DeviceBytes,
    long HostBytes,
    bool LegacyTotalOverride,
    bool ExplicitDeviceOverride,
    bool ExplicitHostOverride)
{
    public long TotalBytes => DeviceBytes + HostBytes;
}

/// <summary>
/// Rough memory footprint of a loaded preset, split into host RAM and device VRAM for memory-group
/// and host-RAM admission:
/// <list type="bullet">
/// <item><b>Device</b>: weights offloaded to the GPU (scaled by <c>-ngl</c> and MoE CPU offload,
/// plus GPU draft/projector as configured), KV cache when offloaded, 5% of GPU weights and 512 MB
/// of compute buffers.</item>
/// <item><b>Host</b>: weights left on the CPU (partial <c>-ngl</c>, MoE expert offload), prompt
/// cache RAM (<c>--cache-ram</c>, llama.cpp-family default 8192 MiB when unset or unlimited), CPU
/// projector/draft, 5% overhead on host weights and 256 MB per-process runtime overhead.</item>
/// </list>
/// A preset can override each part explicitly with <see cref="ModelPreset.DeviceMemoryEstimateMb"/>
/// and <see cref="ModelPreset.HostMemoryEstimateMb"/>. The legacy
/// <see cref="ModelPreset.MemoryEstimateMb"/> is treated as a combined host+device floor rather
/// than a device-only figure.
/// </summary>
public static class PresetMemoryEstimator
{
    private const long Mb = 1024 * 1024;
    private const long ComputeBufferBytes = 512 * Mb;
    private const long HostProcessOverheadBytes = 256 * Mb;
    private const long DefaultCacheRamBytes = 8192 * Mb;
    private const double ExpertShare = 0.75;
    private const double WeightOverheadShare = 0.05;
    private const long DiffusionComputeBufferBytes = 2048 * Mb;

    /// <summary>
    /// Backwards-compatible accessor for the device (VRAM) estimate. Prefer
    /// <see cref="Estimate"/> when host RAM matters too.
    /// </summary>
    public static long EstimateBytes(ModelPreset preset, LocalModel? model, Func<string, long?> fileSize, ServerEngine engine = ServerEngine.LlamaCpp)
        => Estimate(preset, model, fileSize, engine).DeviceBytes;

    public static long EstimateDeviceBytes(ModelPreset preset, LocalModel? model, Func<string, long?> fileSize, ServerEngine engine = ServerEngine.LlamaCpp)
        => Estimate(preset, model, fileSize, engine).DeviceBytes;

    public static long EstimateHostBytes(ModelPreset preset, LocalModel? model, Func<string, long?> fileSize, ServerEngine engine = ServerEngine.LlamaCpp)
        => Estimate(preset, model, fileSize, engine).HostBytes;

    public static PresetMemoryEstimate Estimate(ModelPreset preset, LocalModel? model, Func<string, long?> fileSize, ServerEngine engine = ServerEngine.LlamaCpp)
    {
        long device;
        long host;
        (device, host) = engine switch
        {
            ServerEngine.StableDiffusionCpp => DiffusionEstimate(preset, fileSize),
            ServerEngine.Vllm => VllmEstimate(preset),
            ServerEngine.Transformers => (2048 * Mb, HostProcessOverheadBytes),
            ServerEngine.AudioCpp => AudioEstimate(preset, fileSize),
            ServerEngine.TensorFold => TensorFoldEstimate(preset, model, fileSize),
            _ => LlamaCppFamilyEstimate(preset, model, fileSize, engine),
        };

        return ApplyOverrides(preset, device, host, preset.MemoryEstimateMb is > 0 ? preset.MemoryEstimateMb.Value * Mb : null);
    }

    private static PresetMemoryEstimate ApplyOverrides(ModelPreset preset, long device, long host, long? legacyTotal)
    {
        bool explicitDevice = preset.DeviceMemoryEstimateMb is > 0;
        bool explicitHost = preset.HostMemoryEstimateMb is > 0;
        bool legacyOverride = false;

        if (explicitDevice)
            device = preset.DeviceMemoryEstimateMb!.Value * Mb;
        if (explicitHost)
            host = preset.HostMemoryEstimateMb!.Value * Mb;

        // The legacy field represented combined host+VRAM. Keep its magnitude as a floor for the
        // total when no explicit split was configured, so older overrides remain conservative
        // without incorrectly charging host RAM to the device budget.
        if (legacyTotal is { } total && !explicitDevice && !explicitHost)
        {
            legacyOverride = true;
            if (total > device + host)
                host = total - device;
        }

        return new PresetMemoryEstimate(device, host, legacyOverride, explicitDevice, explicitHost);
    }

    private static (long Device, long Host) DiffusionEstimate(ModelPreset preset, Func<string, long?> fileSize)
    {
        var files = StableDiffusionPresetSettings.ModelFiles(preset).Select(f => ModelFileBytes(f, fileSize)).ToList();
        bool offload = preset.EngineSettings.TryGetValue(StableDiffusionPresetSettings.OffloadToCpu, out var raw)
            && bool.TryParse(raw, out var on) && on;
        long weights = offload ? files.DefaultIfEmpty(0).Max() : files.Sum();
        long device = weights + (long)(weights * WeightOverheadShare) + DiffusionComputeBufferBytes;
        long host = HostProcessOverheadBytes + (offload ? files.DefaultIfEmpty(0).Min() : 0);
        return (device, host);
    }

    private static (long Device, long Host) VllmEstimate(ModelPreset preset)
    {
        long device = preset.EngineSettings.TryGetValue(VllmPresetSettings.VramGb, out var gb)
            && double.TryParse(gb, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var vram) && vram > 0
            ? (long)(vram * 1024 * Mb)
            : ComputeBufferBytes;
        return (device, HostProcessOverheadBytes);
    }

    private static (long Device, long Host) AudioEstimate(ModelPreset preset, Func<string, long?> fileSize)
    {
        long audioWeights = ModelFileBytes(preset.ModelPath, fileSize);
        long device = audioWeights > 0 ? audioWeights + ComputeBufferBytes : 8192 * Mb;
        return (device, HostProcessOverheadBytes);
    }

    private static (long Device, long Host) TensorFoldEstimate(ModelPreset preset, LocalModel? model, Func<string, long?> fileSize)
    {
        long? explicitBytes = TensorFoldPresetSettings.VramBytes(preset);
        if (explicitBytes is { } b)
            return (b, HostProcessOverheadBytes);

        if (model is { Format: ModelFormat.Checkpoint, FileSizeBytes: > 0 } checkpoint)
        {
            long weights = checkpoint.FileSizeBytes.Value;
            return (weights + (long)(weights * WeightOverheadShare) + ComputeBufferBytes, HostProcessOverheadBytes);
        }

        return (ComputeBufferBytes, HostProcessOverheadBytes);
    }

    private static (long Device, long Host) LlamaCppFamilyEstimate(
        ModelPreset preset, LocalModel? model, Func<string, long?> fileSize, ServerEngine engine)
    {
        long totalWeights = ModelFileBytes(preset.ModelPath, fileSize);
        int? layers = model?.BlockCount;

        double gpuFraction = 1.0;
        if (preset.GpuLayers is int ngl and >= 0)
        {
            if (ngl == 0)
                gpuFraction = 0;
            else if (layers is > 0 && ngl < layers)
                gpuFraction = (double)ngl / layers.Value;
        }

        double cpuMoeShare = 0;
        if (preset.CpuMoe == true)
            cpuMoeShare = ExpertShare;
        else if (preset.NCpuMoe is > 0 && layers is > 0)
            cpuMoeShare = ExpertShare * Math.Min(1.0, (double)preset.NCpuMoe.Value / layers.Value);

        double gpuWeightFactor = Math.Clamp(gpuFraction, 0, 1) * (1 - cpuMoeShare);
        long deviceWeights = (long)(totalWeights * gpuWeightFactor);
        long hostWeights = Math.Max(0, totalWeights - deviceWeights);

        // Optional projector: follows --mmproj-offload; default is CPU unless explicitly offloaded.
        long mmprojBytes = string.IsNullOrWhiteSpace(preset.Mmproj) ? 0 : fileSize(preset.Mmproj) ?? 0;
        if (mmprojBytes > 0 && preset.MmprojOffload == true)
            deviceWeights += mmprojBytes;
        else
            hostWeights += mmprojBytes;

        // Draft model: small, on GPU unless explicitly assigned to CPU.
        if (!string.IsNullOrWhiteSpace(preset.SpecDraftModel))
        {
            long draftBytes = ModelFileBytes(preset.SpecDraftModel, fileSize);
            if (preset.SpecDraftDevice is { } deviceName
                && deviceName.Contains("cpu", StringComparison.OrdinalIgnoreCase))
                hostWeights += draftBytes;
            else
                deviceWeights += draftBytes;
        }

        long kvBytes = KvCacheBytes(preset, model);
        bool kvOnDevice = preset.KvOffload != false;

        long device = deviceWeights
            + (kvOnDevice ? kvBytes : 0)
            + (long)(deviceWeights * WeightOverheadShare)
            + (gpuFraction > 0 || deviceWeights > 0 ? ComputeBufferBytes : 0);

        bool llamaFamily = engine == ServerEngine.LlamaCpp;
        long cacheRam = llamaFamily ? CacheRamBytes(preset) : 0;

        long host = hostWeights
            + (long)(hostWeights * WeightOverheadShare)
            + (kvOnDevice ? 0 : kvBytes)
            + cacheRam
            + HostProcessOverheadBytes;

        return (device, host);
    }

    private static long CacheRamBytes(ModelPreset preset)
    {
        // llama.cpp's --cache-ram default is 8192 MiB; -1 means no limit (use the default figure
        // as a conservative planning number), 0 disables it, positive values are MiB.
        if (preset.CacheRam is null or < 0)
            return DefaultCacheRamBytes;
        return preset.CacheRam.Value * Mb;
    }

    /// <summary>Bytes per KV-cache element for a <c>-ctk</c>/<c>-ctv</c> type (block-quant sizes included).</summary>
    public static double KvElementBytes(string? cacheType) => cacheType?.ToLowerInvariant() switch
    {
        "f32" => 4,
        "q8_0" => 34.0 / 32,
        "q5_1" => 24.0 / 32,
        "q5_0" => 22.0 / 32,
        "q4_1" => 20.0 / 32,
        "q4_0" or "iq4_nl" => 18.0 / 32,
        _ => 2, // f16 / bf16 / llama.cpp's default
    };

    private static long KvCacheBytes(ModelPreset preset, LocalModel? model)
    {
        if (model is not { BlockCount: > 0, HeadCount: > 0, EmbeddingLength: > 0 })
            return 0;

        long context = preset.ConfiguredContextSize() ?? preset.GgufContextLength ?? model.ContextLength ?? 4096;
        int kvHeads = model.KvHeadCount is > 0 ? model.KvHeadCount.Value : model.HeadCount!.Value;
        double headDim = (double)model.EmbeddingLength!.Value / model.HeadCount!.Value;
        double perToken = model.BlockCount!.Value * kvHeads * headDim
            * (KvElementBytes(preset.CacheTypeK) + KvElementBytes(preset.CacheTypeV));

        return (long)(context * perToken);
    }

    private static long ModelFileBytes(string? path, Func<string, long?> fileSize)
    {
        if (string.IsNullOrWhiteSpace(path))
            return 0;

        return SplitGguf.AllShards(path).Sum(shard => fileSize(shard) ?? 0);
    }

    /// <summary>Default file-size lookup: the file's length on disk, or null if it can't be read.</summary>
    public static long? FileSizeOnDisk(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : null; }
        catch { return null; }
    }
}
