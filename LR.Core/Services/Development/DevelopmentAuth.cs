using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Models;

namespace LR.Core.Services.Development;

/// <summary>Local admin token file (mode 600) + scoped bridge credential authentication.</summary>
public sealed class DevelopmentAdminTokenStore
{
    private readonly string _path;
    private readonly string? _envToken;
    private readonly object _lock = new();
    private string? _cached;

    public DevelopmentAdminTokenStore(string dbPath)
    {
        var envFile = Environment.GetEnvironmentVariable("LR_GUIDED_ADMIN_TOKEN_FILE");
        _path = !string.IsNullOrWhiteSpace(envFile) ? Path.GetFullPath(envFile) : Path.GetFullPath(dbPath + ".guided-admin.token");
        _envToken = Environment.GetEnvironmentVariable("LR_GUIDED_ADMIN_TOKEN");
    }

    public string TokenFilePath => _path;

    public string GetOrCreateToken()
    {
        if (!string.IsNullOrEmpty(_envToken))
            return _envToken!;
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(_cached))
                return _cached!;
            try
            {
                if (File.Exists(_path))
                {
                    var existing = File.ReadAllText(_path).Trim();
                    if (existing.Length >= 16)
                    {
                        _cached = existing;
                        return existing;
                    }
                }
            }
            catch
            {
                // fall through to regenerate
            }
            var bytes = RandomNumberGenerator.GetBytes(32);
            var token = "gda_" + Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, token + "\n");
            try
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // best effort on filesystems without POSIX modes
            }
            _cached = token;
            return token;
        }
    }

    public bool Verify(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;
        string expected;
        try
        {
            expected = GetOrCreateToken();
        }
        catch
        {
            return false;
        }
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}

public sealed record DevelopmentPrincipal(
    bool IsAdmin,
    Guid? CredentialId,
    string? ProjectId,
    string Source)
{
    public bool CanAccessProject(string projectId) =>
        IsAdmin || (ProjectId is not null && string.Equals(ProjectId, projectId, StringComparison.Ordinal));
}

public static class DevelopmentRedactor
{
    private static readonly Regex Bearer = new(@"(?i)(authorization\s*[:=]\s*bearer\s+)[A-Za-z0-9._~+/=-]+", RegexOptions.Compiled);
    private static readonly Regex KeyValue = new(@"(?i)\b(api[_-]?key|token|secret|password|passwd|pwd)\b(\s*[:=]\s*)([""']?)([^\s""',;]+)", RegexOptions.Compiled);
    private static readonly Regex Sk = new(@"\bsk-[A-Za-z0-9_-]{12,}\b", RegexOptions.Compiled);
    private static readonly Regex Lre = new(@"\blre_[A-Za-z0-9_-]{12,}\b", RegexOptions.Compiled);
    private static readonly Regex Gdle = new(@"\bgd[a-z]?_[A-Za-z0-9_-]{12,}\b", RegexOptions.Compiled);
    private static readonly Regex Ghp = new(@"\bgh[pousr]_[A-Za-z0-9]{20,}\b", RegexOptions.Compiled);
    private static readonly Regex PrivateKey = new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled | RegexOptions.Singleline);

    public static string Redact(string? text, int maxLen = 4000)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var s = text;
        s = Bearer.Replace(s, "$1<redacted>");
        s = KeyValue.Replace(s, m => $"{m.Groups[1].Value}{m.Groups[2].Value}{m.Groups[3].Value}<redacted>");
        s = Sk.Replace(s, "<redacted>");
        s = Lre.Replace(s, "<redacted>");
        s = Gdle.Replace(s, "<redacted>");
        s = Ghp.Replace(s, "<redacted>");
        s = PrivateKey.Replace(s, "<redacted>");
        if (s.Length > maxLen)
            s = s[..Math.Max(0, maxLen - 24)] + "\n...[truncated]...";
        return s;
    }

    public static JsonNode? SanitizeNode(JsonNode? node, int maxString = 2000)
    {
        if (node is null)
            return null;
        if (node is JsonObject obj)
        {
            var outObj = new JsonObject();
            foreach (var kv in obj)
            {
                var low = kv.Key.ToLowerInvariant();
                if (low.Contains("authorization") || low.Contains("api_key") || low.Contains("apikey") ||
                    low.Contains("secret") || low.Contains("password") || low.Contains("token"))
                {
                    outObj[kv.Key] = "<redacted>";
                }
                else
                {
                    outObj[kv.Key] = SanitizeNode(kv.Value, maxString);
                }
            }
            return outObj;
        }
        if (node is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var item in arr)
                outArr.Add(SanitizeNode(item, maxString));
            return outArr;
        }
        if (node is JsonValue val && val.TryGetValue<string>(out var s))
            return JsonValue.Create(Redact(s, maxString));
        return node.DeepClone();
    }

    public static JsonNode? SanitizeJsonString(string? json, int maxChars = 8192)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            var node = JsonNode.Parse(json);
            var sanitized = SanitizeNode(node);
            var text = sanitized?.ToJsonString() ?? "null";
            if (text.Length > maxChars)
            {
                return new JsonObject
                {
                    ["truncated"] = true,
                    ["excerpt"] = Redact(text, maxChars - 80)
                };
            }
            return sanitized;
        }
        catch
        {
            return JsonValue.Create(Redact(json, maxChars));
        }
    }

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static string GenerateCredentialToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return "gd_" + Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}

public static class DevelopmentJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public static JsonObject ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new JsonObject();
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    public static string Serialize(JsonNode? node) => node?.ToJsonString(Options) ?? "null";

    public static JsonNode? ParseNode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonNode.Parse(json);
        }
        catch
        {
            return JsonValue.Create(DevelopmentRedactor.Redact(json, 2000));
        }
    }

    public static JsonObject FromAnonymous(object value)
    {
        var node = JsonSerializer.SerializeToNode(value, Options);
        return node as JsonObject ?? new JsonObject();
    }

    public static List<string> ReadStringList(string? json, int maxItems = 100, int maxLen = 4000)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
            return list;
        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        var clean = s.Trim();
                        if (clean.Length > 0)
                            list.Add(clean.Length > maxLen ? clean[..maxLen] : clean);
                        if (list.Count >= maxItems)
                            break;
                    }
                }
            }
        }
        catch
        {
            // ignore malformed stored array
        }
        return list;
    }

    public static JsonArray StringArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values)
            arr.Add(v);
        return arr;
    }
}
