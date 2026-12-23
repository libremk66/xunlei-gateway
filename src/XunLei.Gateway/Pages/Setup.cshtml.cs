using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using XunLei.Gateway.Services;

namespace XunLei.Gateway.Pages;

[AllowAnonymous]
public sealed class SetupModel : PageModel
{
    private readonly AdminStore _admins;

    public SetupModel(AdminStore admins)
    {
        _admins = admins;
    }

    [BindProperty]
    public string Username { get; set; } = "admin";

    [BindProperty]
    public string Password { get; set; } = "";

    [BindProperty]
    public string ConfirmPassword { get; set; } = "";

    public async Task<IActionResult> OnGetAsync()
    {
        if (await _admins.HasAdminAsync())
        {
            return RedirectToPage("/Account/Login");
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (await _admins.HasAdminAsync())
        {
            return RedirectToPage("/Account/Login");
        }

        if (string.IsNullOrWhiteSpace(Username))
        {
            ModelState.AddModelError(string.Empty, "用户名不能为空。");
        }
        else if (Username.Trim().Length > 64)
        {
            ModelState.AddModelError(string.Empty, "用户名最多 64 个字符。");
        }

        if (Password.Length < 8)
        {
            ModelState.AddModelError(string.Empty, "管理员密码至少 8 位。");
        }
        else if (!string.Equals(Password, ConfirmPassword, StringComparison.Ordinal))
        {
            ModelState.AddModelError(string.Empty, "两次输入的密码不一致。");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (!await _admins.CreateAdminAsync(Username, Password))
        {
            ModelState.AddModelError(string.Empty, "创建管理员失败；可能已经初始化。");
            return Page();
        }

        await SignInAsync(Username.Trim());
        return RedirectToPage("/Index");
    }

    private async Task SignInAsync(string username)
    {
        var identity = new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Name, username) },
            CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity));
    }
}
