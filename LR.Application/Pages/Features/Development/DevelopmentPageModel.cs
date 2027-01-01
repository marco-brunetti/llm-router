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
