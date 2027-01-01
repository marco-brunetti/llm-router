using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

using LR.Application.Services;
using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services.Development;

namespace LR.Application.Pages.Features.Development;

public abstract class DevelopmentPageModel : PageModel
{
    protected DevelopmentPageAuth PageAuth => HttpContext.RequestServices.GetRequiredService<DevelopmentPageAuth>();
    protected DevelopmentAdminTokenStore AdminTokens => HttpContext.RequestServices.GetRequiredService<DevelopmentAdminTokenStore>();

    public string? LoginError { get; set; }
    public string? FlashMessage { get; set; }
    public string? ErrorMessage { get; set; }

    protected async Task<DevelopmentSettings> GetSettingsAsync()
    {
        var db = HttpContext.RequestServices.GetRequiredService<LRDbContext>();
        return await db.DevelopmentSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1) ?? new DevelopmentSettings();
    }

    protected IActionResult RequireLogin()
    {
        if (PageAuth.IsAuthenticated(HttpContext))
            return Page();
        return Redirect("/Features/Development/Login?ReturnUrl=" + Uri.EscapeDataString(Request.Path + Request.QueryString));
    }

    public IActionResult OnPostLogout()
    {
        PageAuth.SignOut(HttpContext);
        return Redirect("/Features/Development/Login");
    }

    public string Num(System.Text.Json.Nodes.JsonNode? n)
    {
        if (n is null) return "—";
        if (n is System.Text.Json.Nodes.JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) return l.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            if (v.TryGetValue<int>(out var i)) return ((long)i).ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        }
        var t = n.ToJsonString();
        return t.Length > 80 ? t[..80] + "…" : t;
    }

    public string Str(System.Text.Json.Nodes.JsonNode? n)
    {
        if (n is null) return "—";
        if (n is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s)) return s;
        var t = n.ToJsonString();
        return t.Length > 120 ? t[..120] + "…" : t;
    }

    public bool IsTrue(System.Text.Json.Nodes.JsonNode? n) =>
        n is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public long IntOf(System.Text.Json.Nodes.JsonNode? n)
    {
        if (n is System.Text.Json.Nodes.JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (long)d;
        }
        return 0;
    }
}

public sealed class DevelopmentLoginModel : PageModel
{
    private readonly DevelopmentPageAuth _auth;

    public DevelopmentLoginModel(DevelopmentPageAuth auth)
    {
        _auth = auth;
    }

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    [BindProperty]
    public string? Token { get; set; }

    public string? Error { get; set; }

    public IActionResult OnGet()
    {
        if (_auth.IsAuthenticated(HttpContext))
            return Redirect(SafeReturn());
        return Page();
    }

    public IActionResult OnPost()
    {
        if (!_auth.TryLogin(Token))
        {
            Error = "Invalid local administration token.";
            return Page();
        }
        _auth.SignIn(HttpContext);
        return Redirect(SafeReturn());
    }

    public IActionResult OnPostLogout()
    {
        _auth.SignOut(HttpContext);
        return Redirect("/Features/Development/Login");
    }

    private string SafeReturn()
    {
        if (!string.IsNullOrWhiteSpace(ReturnUrl) && ReturnUrl.StartsWith("/Features/Development", StringComparison.Ordinal) && !ReturnUrl.StartsWith("//"))
            return ReturnUrl;
        return "/Features/Development/Settings";
    }
}
