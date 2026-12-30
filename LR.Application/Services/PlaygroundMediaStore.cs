using System.Text.Json;

namespace LR.Application.Services;

/// <summary>
/// Stores generated Playground media (audio, images, video, artifacts) on the router's data disk
/// and serves it back through opaque ids. Files are filesystem paths under one fixed root; callers
/// never pass paths, only ids validated to <c>Guid "N"</c> format.
/// </summary>
public sealed class PlaygroundMediaStore
{
    public const long MaxUploadBytes = 256L * 1024 * 1024;
    public const long MaxInlineVoiceRefBytes = 5L * 1024 * 1024;
    private const long DefaultMaxStoreBytes = 4L * 1024 * 1024 * 1024;

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".flac", ".ogg", ".opus", ".m4a",
        ".png", ".jpg", ".jpeg", ".webp", ".gif",
        ".mp4", ".webm", ".avi",
        ".mid", ".midi",
        ".abc", ".json", ".txt", ".bin",
    };
    private static readonly Dictionary<string, string> MimeByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".wav"] = "audio/wav",
        [".mp3"] = "audio/mpeg",
        [".flac"] = "audio/flac",
        [".ogg"] = "audio/ogg",
        [".opus"] = "audio/ogg",
        [".m4a"] = "audio/mp4",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".avi"] = "video/x-msvideo",
        [".mid"] = "audio/midi",
        [".midi"] = "audio/midi",
        [".abc"] = "text/vnd.abc; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".bin"] = "application/octet-stream",
    };

    private readonly string _root;
    private readonly TimeSpan _retention;
    private readonly long _maxBytes;
    private readonly object _cleanupLock = new();
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    public PlaygroundMediaStore()
    {
        _root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "playground-media");
        Directory.CreateDirectory(_root);
        _retention = TimeSpan.FromDays(EnvInt("LR_PLAYGROUND_MEDIA_RETENTION_DAYS", 7, 1, 3650));
        _maxBytes = EnvLong("LR_PLAYGROUND_MEDIA_MAX_BYTES", DefaultMaxStoreBytes, 16L * 1024 * 1024, 1L << 50);
    }

    public string Root => _root;

    public TimeSpan Retention => _retention;

    public long MaxBytes => _maxBytes;

    public static bool IsAllowedExtension(string extension) => AllowedExtensions.Contains(extension);

    public static string MimeForExtension(string extension) =>
        MimeByExtension.TryGetValue(extension, out var mime) ? mime : "application/octet-stream";

    public static string ExtensionForMime(string? mime)
    {
        if (string.IsNullOrWhiteSpace(mime)) return ".bin";
        var bare = mime.Split(';', 2)[0].Trim().ToLowerInvariant();
        return bare switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
            "audio/mpeg" or "audio/mp3" => ".mp3",
            "audio/flac" or "audio/x-flac" => ".flac",
            "audio/ogg" or "audio/opus" => ".ogg",
            "audio/mp4" or "audio/m4a" or "audio/x-m4a" => ".m4a",
            "image/png" => ".png",
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "video/mp4" => ".mp4",
            "video/webm" => ".webm",
            "video/x-msvideo" or "video/avi" => ".avi",
            "audio/midi" or "audio/x-midi" => ".mid",
            "text/vnd.abc" => ".abc",
            "application/json" => ".json",
            "text/plain" => ".txt",
            _ => ".bin",
        };
    }

    public Task<string> SaveAsync(byte[] bytes, string extension, string? mime = null, string? originalName = null, CancellationToken cancellationToken = default) =>
        SaveAsync(bytes, extension, mime, originalName, null, cancellationToken);

    public async Task<string> SaveAsync(byte[] bytes, string extension, string? mime, string? originalName,
        IReadOnlyDictionary<string, string>? metadata, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeExtension(extension);
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(_root, id + normalized);
        await File.WriteAllBytesAsync(path, bytes, cancellationToken);
        await WriteSidecarAsync(id, normalized, mime, originalName, bytes.LongLength, metadata, cancellationToken);
        CleanupIfDue();
        return id;
    }

    public Task<string> SaveStreamAsync(Stream stream, string extension, string? mime = null, string? originalName = null, CancellationToken cancellationToken = default) =>
        SaveStreamAsync(stream, extension, mime, originalName, null, cancellationToken);

    public async Task<string> SaveStreamAsync(Stream stream, string extension, string? mime, string? originalName,
        IReadOnlyDictionary<string, string>? metadata, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeExtension(extension);
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(_root, id + normalized);
        long size;
        await using (var target = File.Create(path))
        {
            await stream.CopyToAsync(target, cancellationToken);
            size = target.Length;
        }
        await WriteSidecarAsync(id, normalized, mime, originalName, size, metadata, cancellationToken);
        CleanupIfDue();
        return id;
    }

    public SavedMedia? Get(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        foreach (var ext in AllowedExtensions)
        {
            var path = Path.Combine(_root, id + ext);
            if (!File.Exists(path)) continue;
            var mime = MimeByExtension.GetValueOrDefault(ext, "application/octet-stream");
            string? original = null;
            var meta = ReadSidecar(id);
            if (meta is not null)
            {
                original = meta.OriginalName;
                if (!string.IsNullOrWhiteSpace(meta.Mime)) mime = meta.Mime;
            }
            return new SavedMedia(id, path, mime, original ?? Path.GetFileName(path));
        }
        return null;
    }

    public IReadOnlyDictionary<string, string>? GetMetadata(string id) => ReadSidecar(id)?.Metadata;

    public string? GetSidecarPath(string id) =>
        Guid.TryParseExact(id, "N", out _) ? Path.Combine(_root, id + ".meta.json") : null;

    public string? GetChecksumPath(string id) => GetSidecarPath(id);

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) extension = ".bin";
        if (!extension.StartsWith('.')) extension = "." + extension;
        if (!AllowedExtensions.Contains(extension))
            throw new InvalidOperationException($"Media extension '{extension}' is not allowed.");
        return extension.ToLowerInvariant();
    }

    private async Task WriteSidecarAsync(string id, string extension, string? mime, string? originalName,
        long size, IReadOnlyDictionary<string, string>? metadata, CancellationToken cancellationToken)
    {
        var meta = new MediaSidecar
        {
            Id = id,
            Extension = extension,
            Mime = mime ?? MimeByExtension.GetValueOrDefault(extension, "application/octet-stream"),
            OriginalName = originalName,
            Size = size,
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata = metadata is { Count: > 0 } ? new Dictionary<string, string>(metadata) : null,
        };
        await File.WriteAllTextAsync(Path.Combine(_root, id + ".meta.json"), JsonSerializer.Serialize(meta), cancellationToken);
    }

    private MediaSidecar? ReadSidecar(string id)
    {
        foreach (var name in new[] { id + ".meta.json", id + ".json" })
        {
            var metaPath = Path.Combine(_root, name);
            if (!File.Exists(metaPath)) continue;
            try
            {
                var meta = JsonSerializer.Deserialize<MediaSidecar>(File.ReadAllText(metaPath));
                if (meta is not null && string.Equals(meta.Id, id, StringComparison.OrdinalIgnoreCase))
                    return meta;
            }
            catch { /* legacy/unrelated JSON */ }
        }
        return null;
    }

    private void CleanupIfDue()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastCleanup < TimeSpan.FromHours(1)) return;
        Cleanup(force: false);
    }

    /// <summary>
    /// Deletes expired media (files older than retention) and oldest media groups until the store
    /// fits under its configured byte cap. Safe to call periodically; a normal save triggers it at
    /// most once per hour.
    /// </summary>
    public void Cleanup(bool force = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (!force && now - _lastCleanup < TimeSpan.FromHours(1)) return;
        lock (_cleanupLock)
        {
            if (!force && now - _lastCleanup < TimeSpan.FromHours(1)) return;
            _lastCleanup = now;
            try
            {
                if (!Directory.Exists(_root)) return;
                var cutoffUtc = DateTime.UtcNow - _retention;
                var groups = new Dictionary<string, List<(FileInfo File, bool Media)>>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in Directory.EnumerateFiles(_root))
                {
                    var info = new FileInfo(path);
                    var name = info.Name;
                    var dot = name.IndexOf('.');
                    if (dot != 32) continue;
                    var id = name[..dot];
                    if (!Guid.TryParseExact(id, "N", out _)) continue;
                    var isSidecar = name.EndsWith(".meta.json", StringComparison.OrdinalIgnoreCase);
                    if (!isSidecar && !AllowedExtensions.Contains(Path.GetExtension(name))) continue;
                    if (!groups.TryGetValue(id, out var list))
                        groups[id] = list = [];
                    list.Add((info, !isSidecar));
                }

                // Expire old media and their sidecars. Base expiry on the media file's age, not
                // the sidecar's: rewriting metadata must not keep an expired payload alive.
                foreach (var group in groups.Values)
                {
                    var mediaItems = group.Where(item => item.Media).ToList();
                    var expired = mediaItems.Count == 0
                        ? group.All(item => item.File.LastWriteTimeUtc < cutoffUtc)
                        : mediaItems.All(item => item.File.LastWriteTimeUtc < cutoffUtc);
                    if (expired)
                    {
                        foreach (var item in group) TryDelete(item.File.FullName);
                        group.Clear();
                    }
                    else
                    {
                        // Legacy sidecars may be stored as <id>.json alongside the media. Remove one
                        // that is older than retention only when no media in the group needs it.
                        foreach (var item in group.Where(i => !i.Media).ToList())
                        {
                            if (item.File.LastWriteTimeUtc < cutoffUtc && !group.Any(i => i.Media && i.File.LastWriteTimeUtc >= cutoffUtc))
                                TryDelete(item.File.FullName);
                        }
                    }
                }

                // Enforce size cap by removing the oldest media groups.
                long total = Directory.EnumerateFiles(_root).Sum(f => new FileInfo(f).Length);
                if (total > _maxBytes)
                {
                    var ordered = groups
                        .Where(g => g.Value.Count > 0)
                        .Select(g => (Id: g.Key, LastWrite: g.Value.Max(i => i.File.LastWriteTimeUtc), Size: g.Value.Sum(i => i.File.Length)))
                        .OrderBy(x => x.LastWrite)
                        .ToList();
                    foreach (var group in ordered)
                    {
                        if (total <= _maxBytes) break;
                        foreach (var file in groups[group.Id])
                        {
                            TryDelete(file.File.FullName);
                            total -= file.File.Length;
                        }
                    }
                }
            }
            catch { /* cleanup must never break a save */ }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private static int EnvInt(string name, int fallback, int min, int max) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    private static long EnvLong(string name, long fallback, long min, long max) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    private sealed class MediaSidecar
    {
        public string Id { get; set; } = "";
        public string Extension { get; set; } = "";
        public string Mime { get; set; } = "";
        public string? OriginalName { get; set; }
        public long Size { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public Dictionary<string, string>? Metadata { get; set; }
    }
}

public sealed record SavedMedia(string Id, string Path, string Mime, string FileName);
