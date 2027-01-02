using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using LR.Core.Services.Development;

namespace LR.Application.Services.Assistant;

/// <summary>
/// Local-admin session cookie for assistant write mode. Reuses the Guided Development admin
/// token file (mode 600) as the HMAC key, exactly like DevelopmentPageAuth, but with a wider
/// cookie path so the in-page assistant can use it from any dashboard page. The cookie is
/// HttpOnly + SameSite=Strict and only authorizes assistant write proposals — every write still
/// requires an explicit per-action confirmation.
/// </summary>
public sealed class AssistantAdminAuth
{
    public const string CookieName = "lr_assistant_admin";
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);
    private readonly DevelopmentAdminTokenStore _tokens;

    public AssistantAdminAuth(DevelopmentAdminTokenStore tokens)
    {
        _tokens = tokens;
    }

    public bool IsAuthorized(HttpContext http, AssistantOptions options)
    {
        if (!options.RequireAdminForWrite)
            return true;
        return VerifyCookie(http);
    }

    public bool TryUnlock(HttpContext http, string? token)
    {
        if (!_tokens.Verify(token))
            return false;
        SignIn(http);
        return true;
    }

    public void SignIn(HttpContext http)
    {
        var value = CreateCookie(DateTimeOffset.UtcNow);
        http.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = http.Request.IsHttps,
            Path = "/",
            Expires = DateTimeOffset.UtcNow.Add(Lifetime),
            IsEssential = true,
        });
    }

    public void SignOut(HttpContext http)
    {
        http.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            Path = "/",
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = http.Request.IsHttps,
        });
    }

    public bool VerifyCookie(HttpContext http)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var cookie) || string.IsNullOrWhiteSpace(cookie))
            return false;
        var parts = cookie.Split('.', 2);
        if (parts.Length != 2 || !long.TryParse(parts[0], out var ts))
            return false;
        var when = DateTimeOffset.FromUnixTimeSeconds(ts);
        if (DateTimeOffset.UtcNow - when > Lifetime || when - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(5))
            return false;
        var expected = Sign(parts[0]);
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(parts[1]);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private string CreateCookie(DateTimeOffset now)
    {
        var ts = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return ts + "." + Sign(ts);
    }

    private string Sign(string payload)
    {
        string token;
        try
        {
            token = _tokens.GetOrCreateToken();
        }
        catch
        {
            token = "unavailable";
        }
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("assistant-admin\n" + token));
        using var hmac = new HMACSHA256(key);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }
}
