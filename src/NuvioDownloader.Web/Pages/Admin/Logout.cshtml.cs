using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace NuvioDownloader.Web.Pages.Admin;

[Authorize(Roles = "Administrator")]
[RequestSizeLimit(8192)]
public sealed class LogoutModel : PageModel
{
    public IActionResult OnGet()
    {
        Response.Headers.CacheControl = "no-store";
        if (!Request.IsHttps) return StatusCode(StatusCodes.Status426UpgradeRequired);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        Response.Headers.CacheControl = "no-store";
        if (!Request.IsHttps) return StatusCode(StatusCodes.Status426UpgradeRequired);
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Redirect("/admin/login");
    }
}
