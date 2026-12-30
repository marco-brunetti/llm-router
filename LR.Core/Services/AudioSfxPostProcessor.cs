using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using LR.Core.Services.EngineBuilds;

namespace LR.Core.Services;

public enum AudioSfxTrimStatus
{
    Trimmed,
    Silent,
    NoAudio,
    UnsupportedFormat,
}

public readonly record struct AudioSfxWindow(double RequestedSec, double WindowSec, long Seed);

public sealed record AudioSfxTrimInfo(
    double OnsetMs,
    int Peak,
    int OriginalFrames,
    int OutputFrames,
    int SampleRate,
    int Channels);

public sealed record AudioSfxTrimResult(AudioSfxTrimStatus Status, AudioSfxTrimInfo? Info = null, string? Message = null);

public sealed record AudioSfxWavTrimResult(AudioSfxTrimStatus Status, byte[]? Bytes, AudioSfxTrimInfo? Info, string? Message = null);

/// <summary>
/// Router-side sound-effect windowing and leading-silence trimming for audio.cpp presets that opt
/// in through <see cref="AudioPresetSettings.SfxSettingsOf"/>. audio.cpp generates over a fixed
/// canvas and crops its front, so a sound that starts later than the requested duration comes back
/// silent. We request a padded window, find the first audible frame and return the requested span.
/// </summary>
public static class AudioSfxPostProcessor
{
    private const int WavHeaderBytes = 44;

    /// <summary>
    /// Reads the requested output duration from <c>request.options.duration_sec</c>, pads it by the
    /// preset's window settings and writes the padded duration back to the request options.
    /// </summary>
    public static AudioSfxWindow ApplyWindow(JsonObject request, AudioSfxSettings settings)
    {
        if (request["options"] is null)
            request["options"] = new JsonObject();
        if (request["options"] is not JsonObject options)
            throw new InvalidOperationException("options must be a JSON object.");

        var requested = ReadDuration(options["duration_sec"]) ?? settings.DefaultDurationSec;
        if (double.IsNaN(requested) || double.IsInfinity(requested) || requested <= 0)
            throw new InvalidOperationException("duration_sec must be a positive number.");

        var padded = Math.Max(requested + settings.WindowPadSec, settings.MinWindowSec);
        var window = Math.Round(Math.Min(settings.MaxWindowSec, padded), 1, MidpointRounding.AwayFromZero);
        var effectiveWindow = window > requested ? window : requested;
        if (effectiveWindow > requested)
            options["duration_sec"] = effectiveWindow;

        var seed = ReadSeed(options["seed"]) ?? settings.DefaultSeed;
        if (options["seed"] is null)
            options["seed"] = seed;

        return new AudioSfxWindow(requested, effectiveWindow, seed);
    }

    /// <summary>Retry seeds for a request, excluding the primary seed, capped by the preset retry count.</summary>
    public static IReadOnlyList<long> RetrySeedsFor(long primarySeed, AudioSfxSettings settings)
    {
        if (settings.SilenceRetryCount <= 0) return [];
        return settings.SilenceRetrySeeds
            .Where(seed => seed != primarySeed)
            .Take(settings.SilenceRetryCount)
            .ToList();
    }

    /// <summary>Sets the request's seed option (used before retrying a silent result).</summary>
    public static void SetSeed(JsonObject request, long seed)
    {
        if (request["options"] is not JsonObject options)
            throw new InvalidOperationException("options must be a JSON object.");
        options["seed"] = seed;
    }

    /// <summary>
    /// Trims the generated WAV in <c>result.audio</c> to the requested duration starting shortly
    /// before the detected onset. Mutates <paramref name="result"/> only when trimming succeeds.
    /// </summary>
    public static AudioSfxTrimResult TrimResult(JsonObject result, AudioSfxSettings settings, double requestedSec, double windowSec)
    {
        if (result["audio"] is not JsonValue audioValue || !audioValue.TryGetValue<string>(out var encoded) ||
            string.IsNullOrWhiteSpace(encoded))
            return new AudioSfxTrimResult(AudioSfxTrimStatus.NoAudio);

        var prefix = "";
        var payload = encoded;
        if (payload.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = payload.IndexOf(',');
            if (comma < 0) return new AudioSfxTrimResult(AudioSfxTrimStatus.UnsupportedFormat, Message: "audio data URI has no payload.");
            prefix = payload[..(comma + 1)];
            payload = payload[(comma + 1)..];
        }

        byte[] bytes;
        try { bytes = Convert.FromBase64String(payload); }
        catch (FormatException)
        {
            return new AudioSfxTrimResult(AudioSfxTrimStatus.UnsupportedFormat, Message: "audio payload is not valid base64.");
        }

        var trimmed = TrimWav(bytes, requestedSec, settings);
        if (trimmed.Status != AudioSfxTrimStatus.Trimmed || trimmed.Bytes is null)
            return new AudioSfxTrimResult(trimmed.Status, trimmed.Info, trimmed.Message);

        result["audio"] = prefix + Convert.ToBase64String(trimmed.Bytes);
        UpdateTiming(result, trimmed.Info);
        return new AudioSfxTrimResult(AudioSfxTrimStatus.Trimmed, trimmed.Info);
    }

    /// <summary>
    /// Parses a PCM16 RIFF/WAVE buffer, finds the first frame at or above the onset threshold, and
    /// returns a canonical PCM16 WAV of exactly <paramref name="requestedSec"/> seconds starting
    /// <see cref="AudioSfxSettings.PreRollMs"/> before onset. Remaining space is zero-padded.
    /// </summary>
    public static AudioSfxWavTrimResult TrimWav(byte[] wav, double requestedSec, AudioSfxSettings settings)
    {
        if (wav is null || wav.Length < 12 ||
            wav[0] != (byte)'R' || wav[1] != (byte)'I' || wav[2] != (byte)'F' || wav[3] != (byte)'F' ||
            wav[8] != (byte)'W' || wav[9] != (byte)'A' || wav[10] != (byte)'V' || wav[11] != (byte)'E')
            return new AudioSfxWavTrimResult(AudioSfxTrimStatus.UnsupportedFormat, null, null, "audio is not a RIFF/WAVE file.");

        var offset = 12;
        var formatFound = false;
        var dataFound = false;
        var audioFormat = 0;
        var channels = 0;
        var sampleRate = 0;
        var bitsPerSample = 0;
        var dataOffset = 0;
        var dataSize = 0;

        while (offset + 8 <= wav.Length)
        {
            var id = Encoding.ASCII.GetString(wav, offset, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(offset + 4, 4));
            var body = offset + 8;
            if (size < 0 || body + size > wav.Length)
                return new AudioSfxWavTrimResult(AudioSfxTrimStatus.UnsupportedFormat, null, null, "WAV chunk size is invalid.");

            if (id == "fmt " && size >= 16)
            {
                audioFormat = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(body, 2));
                channels = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(body + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(body + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(body + 14, 2));
                formatFound = true;
            }
            else if (id == "data")
            {
                dataOffset = body;
                dataSize = size;
                dataFound = true;
            }

            offset = body + size + (size & 1);
            if (formatFound && dataFound) break;
        }

        if (!formatFound || !dataFound || audioFormat != 1 || bitsPerSample != 16 || channels < 1 || sampleRate < 1)
            return new AudioSfxWavTrimResult(AudioSfxTrimStatus.UnsupportedFormat, null, null,
                "audio WAV must be PCM 16-bit with a valid fmt and data chunk.");

        var blockAlign = channels * 2;
        var frames = dataSize / blockAlign;
        if (frames <= 0)
            return new AudioSfxWavTrimResult(AudioSfxTrimStatus.UnsupportedFormat, null, null, "audio WAV contains no samples.");

        var threshold = Math.Max(1, (int)Math.Round(32768.0 * Math.Pow(10, settings.OnsetThresholdDbfs / 20.0)));
        var onsetFrame = -1;
        var fullPeak = 0;
        for (var frame = 0; frame < frames; frame++)
        {
            var pos = dataOffset + frame * blockAlign;
            var framePeak = 0;
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(pos + channel * 2, 2));
                var magnitude = sample < 0 ? -sample : sample;
                if (magnitude > framePeak) framePeak = magnitude;
            }
            if (framePeak > fullPeak) fullPeak = framePeak;
            if (onsetFrame < 0 && framePeak >= threshold) onsetFrame = frame;
        }

        if (onsetFrame < 0)
        {
            var info = new AudioSfxTrimInfo(0, fullPeak, frames, 0, sampleRate, channels);
            return new AudioSfxWavTrimResult(AudioSfxTrimStatus.Silent, null, info,
                $"audio has no samples at or above {settings.OnsetThresholdDbfs.ToString("0.#", CultureInfo.InvariantCulture)} dBFS (peak {fullPeak}).");
        }

        if (double.IsNaN(requestedSec) || double.IsInfinity(requestedSec) || requestedSec <= 0)
            return new AudioSfxWavTrimResult(AudioSfxTrimStatus.UnsupportedFormat, null, null, "requested duration is invalid.");

        var targetFramesLong = (long)Math.Round(requestedSec * sampleRate);
        if (targetFramesLong < 1) targetFramesLong = 1;
        if (targetFramesLong > int.MaxValue / blockAlign)
            return new AudioSfxWavTrimResult(AudioSfxTrimStatus.UnsupportedFormat, null, null, "requested duration is too large.");
        var targetFrames = (int)targetFramesLong;

        var preRollFrames = (int)Math.Round(settings.PreRollMs * sampleRate / 1000.0);
        var startFrame = Math.Max(0, onsetFrame - preRollFrames);
        var copyFrames = Math.Min(targetFrames, frames - startFrame);
        if (copyFrames < 0) copyFrames = 0;

        var dataBytes = targetFrames * blockAlign;
        var output = new byte[WavHeaderBytes + dataBytes];
        WriteWavHeader(output, sampleRate, channels, dataBytes);
        if (copyFrames > 0)
            Buffer.BlockCopy(wav, dataOffset + startFrame * blockAlign, output, WavHeaderBytes, copyFrames * blockAlign);

        var outputPeak = 0;
        for (var frame = 0; frame < copyFrames; frame++)
        {
            var pos = WavHeaderBytes + frame * blockAlign;
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(pos + channel * 2, 2));
                var magnitude = sample < 0 ? -sample : sample;
                if (magnitude > outputPeak) outputPeak = magnitude;
            }
        }

        var trimmedInfo = new AudioSfxTrimInfo(
            onsetFrame * 1000.0 / sampleRate,
            outputPeak,
            frames,
            targetFrames,
            sampleRate,
            channels);
        return new AudioSfxWavTrimResult(AudioSfxTrimStatus.Trimmed, output, trimmedInfo);
    }

    private static void UpdateTiming(JsonObject result, AudioSfxTrimInfo? info)
    {
        if (info is null || result["timing"] is not JsonObject timing) return;
        var outputMs = info.SampleRate > 0 ? info.OutputFrames * 1000.0 / info.SampleRate : 0;
        if (outputMs <= 0) return;
        timing["audio_duration_ms"] = Math.Round(outputMs, 3);
        if (TryGetNumber(timing["wall_ms"]) is { } wallMs)
            timing["rtf"] = Math.Round(wallMs / outputMs, 4, MidpointRounding.AwayFromZero);
    }

    private static void WriteWavHeader(byte[] buffer, int sampleRate, int channels, int dataBytes)
    {
        Encoding.ASCII.GetBytes("RIFF", buffer.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVE", buffer.AsSpan(8, 4));
        Encoding.ASCII.GetBytes("fmt ", buffer.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(22, 2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(28, 4), sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(32, 2), (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data", buffer.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(40, 4), dataBytes);
    }

    private static long? ReadSeed(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value)
        {
            long seed;
            if (value.TryGetValue<long>(out var l)) seed = l;
            else if (value.TryGetValue<int>(out var i)) seed = i;
            else if (value.TryGetValue<double>(out var d) && d == Math.Floor(d)) seed = (long)d;
            else if (value.TryGetValue<string>(out var s) &&
                     long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                seed = parsed;
            else
                throw new InvalidOperationException("seed must be a whole number between 0 and 4294967295.");
            if (seed < 0 || seed > uint.MaxValue)
                throw new InvalidOperationException("seed must be a whole number between 0 and 4294967295.");
            return seed;
        }
        throw new InvalidOperationException("seed must be a whole number between 0 and 4294967295.");
    }

    private static double? ReadDuration(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var d)) return d;
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<string>(out var s) &&
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        throw new InvalidOperationException("duration_sec must be a number.");
    }

    private static double? TryGetNumber(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var d)) return d;
        if (value.TryGetValue<long>(out var l)) return l;
        return null;
    }
}
