using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace XunLei.Gateway.Pages;

public sealed class DevicesModel : PageModel
{
    public IActionResult OnGet() => RedirectToPage("/Index");
}
