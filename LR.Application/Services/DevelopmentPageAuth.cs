using System.Security.Cryptography;
using System.Text;

using LR.Core.Services.Development;

namespace LR.Application.Services;

/// <summary>
/// Cookie-based local admin session for the Guided Development Razor pages. The cookie is an
/// HMAC-signed timestamp verified against the local admin token file, HttpOnly + SameSite=Strict.
/// API endpoints use bearer tokens, never this cookie, so CSRF cannot drive control APIs.
/// </summary>
public sealed class DevelopmentPageAuth
{
    public const string CookieName = "guided_dev_admin";
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);
    private readonly DevelopmentAdminTokenStore _tokens;

    public DevelopmentPageAuth(DevelopmentAdminTokenStore tokens)
    {
        _tokens = tokens;
    }

    public bool IsAuthenticated(HttpContext http)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var cookie) || string.IsNullOrWhiteSpace(cookie))
            return false;
        return VerifyCookie(cookie);
    }

    public void SignIn(HttpContext http)
    {
        var value = CreateCookie(DateTimeOffset.UtcNow);
        http.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = http.Request.IsHttps,
            Path = "/Features/Development",
            Expires = DateTimeOffset.UtcNow.Add(Lifetime),
            IsEssential = true
        });
    }

    public void SignOut(HttpContext http)
    {
        http.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            Path = "/Features/Development",
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = http.Request.IsHttps
        });
    }

    public bool TryLogin(string? token)
    {
        return _tokens.Verify(token);
    }

    private string CreateCookie(DateTimeOffset now)
    {
        var ts = now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sig = Sign(ts);
        return ts + "." + sig;
    }

    private bool VerifyCookie(string cookie)
    {
        var parts = cookie.Split('.', 2);
        if (parts.Length != 2) return false;
        if (!long.TryParse(parts[0], out var ts)) return false;
        var when = DateTimeOffset.FromUnixTimeSeconds(ts);
        if (DateTimeOffset.UtcNow - when > Lifetime || when - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(5))
            return false;
        var expected = Sign(parts[0]);
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(parts[1]);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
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
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("guided-page-auth\n" + token));
        using var hmac = new HMACSHA256(key);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }
}
