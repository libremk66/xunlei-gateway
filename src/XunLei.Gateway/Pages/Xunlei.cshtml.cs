using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using XunLei.Gateway.Services;

namespace XunLei.Gateway.Pages;

public sealed class XunleiModel : PageModel
{
    private readonly XunleiSecretStore _secrets;
    private readonly LoginService _login;

    public XunleiModel(XunleiSecretStore secrets, LoginService login)
    {
        _secrets = secrets;
        _login = login;
    }

    [BindProperty]
    public string Username { get; set; } = "";

    [BindProperty]
    public string Password { get; set; } = "";

    public string? SavedUsername { get; private set; }
    public bool HasCredentials { get; private set; }
    public bool HasStoredToken { get; private set; }
    public string? TokenExpiresAt { get; private set; }
    public bool LoginConfigured { get; private set; }
    public string? Error { get; private set; }
    public string? Message { get; private set; }
    public LoginOutcome? LastOutcome { get; private set; }
    public DateTimeOffset? TokenUpdatedAt { get; private set; }
    public bool HasRefreshToken { get; private set; }
    public bool ShowLoginSuccess { get; private set; }
    public bool ShowLoginFailure { get; private set; }
    public string? LoginFailureText { get; private set; }
    public string LoginSuccessAt { get; private set; } = "";
    public string LastOutcomeAtMs => LastOutcome?.At.ToUnixTimeMilliseconds().ToString() ?? "0";

    public IActionResult OnGetLoginState()
    {
        Response.Headers.CacheControl = "no-store";
        var outcome = _login.GetLastLoginOutcome();
        return new JsonResult(new
        {
            at = outcome?.At.ToUnixTimeMilliseconds() ?? 0,
            status = outcome?.Status ?? "",
        });
    }

    public async Task OnGetAsync()
    {
        Message = TempData["Message"] as string;
        await LoadAsync();
    }

    public async Task<IActionResult> OnPostSaveAccountAsync()
    {
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrEmpty(Password))
        {
            ModelState.AddModelError(string.Empty, "手机号和密码都不能为空。");
            await LoadAsync();
            return Page();
        }

        try
        {
            await _secrets.SaveCredentialsAsync(Username.Trim(), Password);
            TempData["Message"] = "迅雷账号已加密保存。";
            return RedirectToPage("/Xunlei");
        }
        catch (SecretStoreException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            await LoadAsync();
            return Page();
        }
    }

    public async Task<IActionResult> OnPostClearAccountAsync()
    {
        try
        {
            await _secrets.ClearCredentialsAsync();
            TempData["Message"] = "已删除保存的迅雷账号密码。";
        }
        catch (SecretStoreException ex)
        {
            TempData["Message"] = ex.Message;
        }

        return RedirectToPage("/Xunlei");
    }

    public Task<IActionResult> OnPostStartInteractiveLoginAsync() => StartLoginAsync(true);

    // 兼容旧表单/书签。
    public Task<IActionResult> OnPostStartManualLoginAsync() => StartLoginAsync(true);

    public Task<IActionResult> OnPostStartSmsLoginAsync() => StartLoginAsync(false);

    private async Task<IActionResult> StartLoginAsync(bool interactive)
    {
        try
        {
            var sessionId = await _login.StartAsync(interactive);
            return RedirectToPage("/XunleiLogin", new { id = sessionId });
        }
        catch (LoginUnavailableException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            await LoadAsync();
            return Page();
        }
        catch (SecretStoreException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            await LoadAsync();
            return Page();
        }
    }

    private async Task LoadAsync()
    {
        LoginConfigured = _login.IsConfigured;

        try
        {
            var credentials = await _secrets.GetCredentialsAsync();
            HasCredentials = credentials is not null && !string.IsNullOrWhiteSpace(credentials.Username);
            SavedUsername = HasCredentials ? Mask(credentials!.Username) : null;
            if (HasCredentials && string.IsNullOrEmpty(Username))
            {
                Username = credentials!.Username;
            }
        }
        catch (SecretStoreException ex)
        {
            Error = ex.Message;
        }

        try
        {
            var token = await _secrets.GetTokenAsync();
            HasStoredToken = token is not null && !string.IsNullOrWhiteSpace(token.AccessToken);
            HasRefreshToken = !string.IsNullOrWhiteSpace(token?.RefreshToken);
            TokenExpiresAt = HasStoredToken
                ? token!.ExpiresAt
                : Environment.GetEnvironmentVariable("XUNLEI_TOKEN_EXPIRES_AT");
        }
        catch (SecretStoreException ex)
        {
            Error ??= ex.Message;
        }

        if (string.IsNullOrWhiteSpace(TokenExpiresAt))
        {
            TokenExpiresAt = Environment.GetEnvironmentVariable("XUNLEI_TOKEN_EXPIRES_AT");
        }

        try
        {
            TokenUpdatedAt = await _secrets.GetTokenUpdatedAtAsync();
        }
        catch (Exception)
        {
            TokenUpdatedAt = null;
        }

        LastOutcome = _login.GetLastLoginOutcome();
        var now = DateTimeOffset.UtcNow;
        var outcomeIsFailure = LastOutcome is not null &&
            LastOutcome.Status is ("failed" or "expired" or "cancelled" or "manual_required");

        if (outcomeIsFailure &&
            LastOutcome!.At >= now.AddMinutes(-15) &&
            (TokenUpdatedAt is null || LastOutcome.At >= TokenUpdatedAt))
        {
            ShowLoginFailure = true;
            LoginFailureText = LastOutcome.Error ?? LastOutcome.Status;
        }
        else if (TokenUpdatedAt is not null && TokenUpdatedAt >= now.AddHours(-1))
        {
            ShowLoginSuccess = true;
            LoginSuccessAt = TokenUpdatedAt.Value.ToLocalTime().ToString("HH:mm:ss");
        }
    }

    private static string Mask(string value)
    {
        if (value.Length <= 6)
        {
            return "已保存";
        }

        return $"{value[..3]}****{value[^3..]}";
    }
}
