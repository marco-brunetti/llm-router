using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Mvc;

namespace LR.Application.Pages.Features.Development;

public sealed class AuthorizationModel(LR.Application.Services.DevelopmentPageAuth auth) : DevelopmentPageModel
{
    private static readonly string[] AllowedDays = ["0", "1", "7", "30", "90"];
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex IdRegex = new(@"^[0-9a-f]{32}\z", RegexOptions.Compiled);
    private static readonly Regex CodeHashRegex = new(@"^[0-9a-f]{64}\z", RegexOptions.Compiled);
    private static readonly Regex CodeRegex = new(@"^[0-9A-F]{10}\z", RegexOptions.Compiled);

    public List<PendingView> Pending { get; private set; } = [];
    public List<GrantView> Grants { get; private set; } = [];
    public List<CliTrustView> CliTrustRoots { get; private set; } = [];
    public List<CliConsentView> CliConsents { get; private set; } = [];
    public string Days { get; private set; } = "0";

    private string ConfigDir
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("GUIDED_CONFIG_DIR");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) home = Environment.GetEnvironmentVariable("HOME") ?? "";
            return string.IsNullOrWhiteSpace(configured) ? Path.Combine(home, ".config", "guided-development") : configured;
        }
    }

    private string ApprovalsDir => Path.Combine(ConfigDir, "approvals");
    private string PendingDir => Path.Combine(ApprovalsDir, "pending");
    private string GrantsDir => Path.Combine(ApprovalsDir, "grants");
    private string DaysFile => Path.Combine(ApprovalsDir, "days");
    private string TrustFile => Path.Combine(ConfigDir, "trust.json");
    private string ExternalConsentsFile => Path.Combine(ConfigDir, "external-consents.json");

    public record PendingView(string Id, string Details, bool AllowParent);
    public record GrantView(string Id, string Details, string Kind);
    public record CliTrustView(string Path, string ProjectId, string Alias);
    public record CliConsentView(string Id, string GrantMethod, string ProjectId, string Alias, string RevokedAt, string ExpiresAt);
    private record Entry(string? Details, string? Kind, bool AllowParent, long? Expires, string? CodeHash);

    private static bool IsLoopback(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        return address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4());
    }

    private IActionResult? Guard()
    {
        Response.Headers.CacheControl = "no-store";
        if (!OperatingSystem.IsLinux() || HttpContext.Connection.RemoteIpAddress is not { } ip || !IsLoopback(ip))
            return NotFound();
        return auth.IsAuthenticated(HttpContext) ? null : RequireLogin();
    }

    private static bool IsLink(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null) return true;
            return new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsRegularFile(string path, long maxLength)
    {
        try
        {
            var info = new FileInfo(path);
            return info.LinkTarget is null && info.Exists && (info.Attributes & FileAttributes.Directory) == 0 && info.Length <= maxLength;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void EnsurePrivateDirectory(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(path, mode);
            System.IO.File.SetUnixFileMode(path, mode);
        }
        else
        {
            Directory.CreateDirectory(path);
        }
    }

    private static void SetPrivateFileMode(string path)
    {
        if (OperatingSystem.IsLinux())
            System.IO.File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private IActionResult? VerifyLayout(bool create)
    {
        try
        {
            foreach (var dir in new[] { ApprovalsDir, PendingDir, GrantsDir })
            {
                if (IsLink(dir) || System.IO.File.Exists(dir)) return NotFound();
                if (Directory.Exists(dir) && !new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.Directory)) return NotFound();
            }
            if (IsLink(DaysFile) || Directory.Exists(DaysFile)) return NotFound();
            if (System.IO.File.Exists(DaysFile) && !IsRegularFile(DaysFile, 16)) return NotFound();
            if (create)
            {
                EnsurePrivateDirectory(ApprovalsDir);
                EnsurePrivateDirectory(PendingDir);
                EnsurePrivateDirectory(GrantsDir);
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return NotFound();
        }
    }

    private static IEnumerable<string> Ids(string directory)
    {
        if (!Directory.Exists(directory) || IsLink(directory)) return [];
        try
        {
            return Directory.EnumerateFiles(directory, "*.json")
                .Where(f => IsRegularFile(f, 65535))
                .Select(Path.GetFileNameWithoutExtension)
                .Where(id => id is not null && IdRegex.IsMatch(id))
                .Select(id => id!)
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static Entry? Read(string directory, string id, bool pending)
    {
        if (string.IsNullOrEmpty(id) || !IdRegex.IsMatch(id)) return null;
        var file = Path.Combine(directory, id + ".json");
        try
        {
            if (!IsRegularFile(file, 65535)) return null;
            var entry = JsonSerializer.Deserialize<Entry>(System.IO.File.ReadAllText(file), JsonOpts);
            if (entry?.Details is null || entry.Details.Length > 65535 || entry.Expires is not long expires) return null;
            if (expires < 0) return null;
            if (expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() && (pending || expires != 0)) return null;
            if (!pending && !ValidKind(entry.Kind)) return null;
            if (entry.CodeHash is not null && (!pending || !CodeHashRegex.IsMatch(entry.CodeHash))) return null;
            return entry;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static bool ValidKind(string? kind) => kind is "project" or "parent" or "provider";

    private bool IsLivePending(string id)
    {
        return Read(PendingDir, id, true) is not null && !IsLink(Path.Combine(PendingDir, id + ".answer"))
            && !System.IO.File.Exists(Path.Combine(PendingDir, id + ".answer"));
    }

    private static string HashCode(string code)
    {
        var bytes = SHA256.HashData(Encoding.ASCII.GetBytes(code));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private string ReadDays()
    {
        try
        {
            if (!IsRegularFile(DaysFile, 16)) return "0";
            var value = System.IO.File.ReadAllText(DaysFile, Encoding.ASCII).Trim();
            return AllowedDays.Contains(value) ? value : "0";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "0";
        }
    }

    private static string? ScalarText(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return null;
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "",
            _ => null
        };
        if (text is null) return null;
        return text.Length > 256 ? text[..256] : text;
    }

    private void LoadCliReadOnly()
    {
        CliTrustRoots = [];
        CliConsents = [];
        try
        {
            if (IsLink(ConfigDir)) return;
            if (IsRegularFile(TrustFile, 1048576))
            {
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(TrustFile));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("roots", out var roots)
                    && roots.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in roots.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                        var projectId = ScalarText(prop.Value, "projectId");
                        var alias = ScalarText(prop.Value, "alias");
                        if (projectId is null || alias is null) continue;
                        CliTrustRoots.Add(new(prop.Name, projectId, alias));
                    }
                }
            }
            if (IsRegularFile(ExternalConsentsFile, 1048576))
            {
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(ExternalConsentsFile));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("consents", out var consents)
                    && consents.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in consents.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                        var method = ScalarText(prop.Value, "grantMethod");
                        if (method != "local_cli") continue;
                        var projectId = ScalarText(prop.Value, "projectId") ?? "";
                        var alias = ScalarText(prop.Value, "alias") ?? "";
                        var revokedAt = ScalarText(prop.Value, "revokedAt") ?? "";
                        var expiresAt = ScalarText(prop.Value, "expiresAt") ?? "";
                        CliConsents.Add(new(prop.Name, method, projectId, alias, revokedAt, expiresAt));
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            CliTrustRoots = [];
            CliConsents = [];
        }
    }

    public IActionResult OnGet()
    {
        if (Guard() is { } denied) return denied;
        if (VerifyLayout(false) is { } unsafeLayout) return unsafeLayout;
        var redeemed = TempData.Peek("RedeemedPendingId") as string;
        var redeemedPending = !string.IsNullOrEmpty(redeemed) ? Read(PendingDir, redeemed!, true) : null;
        var redeemedValid = redeemedPending is { CodeHash: not null }
            && !IsLink(Path.Combine(PendingDir, redeemed! + ".answer"))
            && !System.IO.File.Exists(Path.Combine(PendingDir, redeemed! + ".answer"));
        foreach (var id in Ids(PendingDir))
            if (Read(PendingDir, id, true) is { } p && !System.IO.File.Exists(Path.Combine(PendingDir, id + ".answer")))
            {
                if (p.CodeHash is not null && !(redeemedValid && id == redeemed)) continue;
                Pending.Add(new(id, p.Details!, p.AllowParent));
            }
        foreach (var id in Ids(GrantsDir))
            if (Read(GrantsDir, id, false) is { Kind: not null } g)
                Grants.Add(new(id, g.Details!, g.Kind));
        Days = ReadDays();
        LoadCliReadOnly();
        return Page();
    }

    public IActionResult OnPostRedeem(string? code)
    {
        if (Guard() is { } denied) return denied;
        if (VerifyLayout(false) is { } unsafeLayout) return unsafeLayout;
        code = code?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(code) || !CodeRegex.IsMatch(code)) return BadRequest();
        var hash = HashCode(code);
        string? matched = null;
        var matches = 0;
        foreach (var candidate in Ids(PendingDir))
        {
            if (!IsLivePending(candidate)) continue;
            var pending = Read(PendingDir, candidate, true);
            if (pending?.CodeHash is null) continue;
            if (!string.Equals(pending.CodeHash, hash, StringComparison.Ordinal)) continue;
            matches++;
            matched = candidate;
            if (matches > 1) break;
        }
        if (matches != 1 || matched is null)
        {
            TempData.Remove("RedeemedPendingId");
            TempData["RedeemError"] = "No single active request matches that code.";
            return RedirectToPage();
        }
        TempData["RedeemedPendingId"] = matched;
        TempData.Remove("RedeemError");
        return RedirectToPage();
    }

    public IActionResult OnPostDecide(string id, string choice)
    {
        if (Guard() is { } denied) return denied;
        if (VerifyLayout(false) is { } unsafeLayout) return unsafeLayout;
        var pending = Read(PendingDir, id, true);
        if (pending is null || choice is not ("once" or "always" or "deny" or "parent")
                || (choice == "parent" && !pending.AllowParent)) return BadRequest();
        if (pending.CodeHash is not null
            && !string.Equals(TempData.Peek("RedeemedPendingId") as string, id, StringComparison.Ordinal))
            return BadRequest();
        var answer = Path.Combine(PendingDir, id + ".answer");
        if (IsLink(answer) || System.IO.File.Exists(answer)) return new ConflictResult();
        var temp = Path.Combine(PendingDir, "." + id + ".answer." + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(Encoding.ASCII.GetBytes(choice));
            SetPrivateFileMode(temp);
            System.IO.File.Move(temp, answer);
        }
        catch (IOException) { return new ConflictResult(); }
        catch (UnauthorizedAccessException) { return NotFound(); }
        finally
        {
            try { if (System.IO.File.Exists(temp)) System.IO.File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        if (pending.CodeHash is not null) TempData.Remove("RedeemedPendingId");
        return RedirectToPage();
    }

    public IActionResult OnPostRevoke(string id)
    {
        if (Guard() is { } denied) return denied;
        if (VerifyLayout(false) is { } unsafeLayout) return unsafeLayout;
        if (string.IsNullOrEmpty(id) || !IdRegex.IsMatch(id)) return BadRequest();
        var target = Path.Combine(GrantsDir, id + ".json");
        if (IsLink(target)) return NotFound();
        try
        {
            if (System.IO.File.Exists(target)) System.IO.File.Delete(target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return NotFound(); }
        return RedirectToPage();
    }

    public IActionResult OnPostRevokeAll()
    {
        if (Guard() is { } denied) return denied;
        if (VerifyLayout(false) is { } unsafeLayout) return unsafeLayout;
        foreach (var id in Ids(GrantsDir).ToList())
        {
            var target = Path.Combine(GrantsDir, id + ".json");
            if (IsLink(target)) continue;
            try
            {
                if (System.IO.File.Exists(target)) System.IO.File.Delete(target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return RedirectToPage();
    }

    public IActionResult OnPostDefaults(string days)
    {
        if (Guard() is { } denied) return denied;
        if (!AllowedDays.Contains(days)) return BadRequest();
        if (VerifyLayout(true) is { } unsafeLayout) return unsafeLayout;
        if (IsLink(DaysFile) || Directory.Exists(DaysFile)) return NotFound();
        var temp = Path.Combine(ApprovalsDir, ".days." + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(Encoding.ASCII.GetBytes(days));
            SetPrivateFileMode(temp);
            System.IO.File.Move(temp, DaysFile, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new ConflictResult(); }
        finally
        {
            try { if (System.IO.File.Exists(temp)) System.IO.File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return RedirectToPage();
    }
}
