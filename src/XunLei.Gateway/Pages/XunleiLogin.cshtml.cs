using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using XunLei.Gateway.Services;

namespace XunLei.Gateway.Pages;

public sealed class XunleiLoginModel : PageModel
{
    private readonly LoginService _login;
    private readonly FeishuService _feishu;

    public XunleiLoginModel(LoginService login, FeishuService feishu)
    {
        _login = login;
        _feishu = feishu;
    }

    [BindProperty(SupportsGet = true)]
    public string? Id { get; set; }

    [BindProperty]
    public string Code { get; set; } = "";

    public LoginStatus? Status { get; private set; }
    public string? Error { get; private set; }
    public bool ShouldRefresh { get; private set; }
    public bool FeishuEnabled { get; private set; }

    public string StatusText => Status?.Status switch
    {
        "starting" => "正在启动浏览器…",
        "waiting_manual" => "请在页面内浏览器完成登录",
        "sms_requested" => "短信已发送，等待输入",
        "submitting" => "正在提交验证码…",
        "success" => "登录成功，token 已保存",
        "failed" => "登录失败",
        "expired" => "登录会话已超时",
        "cancelled" => "登录已取消",
        "manual_required" => "需要人工完成验证",
        _ => Status?.Status ?? "",
    };

    public async Task<IActionResult> OnGetAsync(string? id)
    {
        Id = id;
        if (string.IsNullOrWhiteSpace(Id))
        {
            return RedirectToPage("/Xunlei");
        }

        await RefreshAsync();
        return Page();
    }

    public async Task<IActionResult> OnGetStateAsync(string? id)
    {
        Response.Headers.CacheControl = "no-store";

        if (string.IsNullOrWhiteSpace(id))
        {
            return new JsonResult(new { status = "failed", error = "缺少登录会话。" });
        }

        try
        {
            var status = await _login.RefreshAsync(id);
            return new JsonResult(new { status = status.Status, error = status.Error });
        }
        catch (LoginUnavailableException ex)
        {
            return new JsonResult(new { status = "failed", error = ex.Message });
        }
    }

    public async Task<IActionResult> OnGetFrameAsync(string? id, int after = 0, double wait = 0)
    {
        Response.Headers.CacheControl = "no-store";
        if (string.IsNullOrWhiteSpace(id) || wait < 0 || wait > 5)
        {
            return BadRequest();
        }

        try
        {
            var (data, seq, error) = await _login.GetFrameAsync(id, Math.Max(0, after), wait);
            if (data is null || data.Length == 0)
            {
                return error == "no_frame" ? StatusCode(204) : StatusCode(502);
            }

            Response.Headers["X-Frame-Seq"] = seq;
            return File(data, "image/jpeg");
        }
        catch (LoginUnavailableException)
        {
            return StatusCode(502);
        }
    }

    public async Task<IActionResult> OnPostInputAsync(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return BadRequest();
        }

        try
        {
            using var reader = new StreamReader(Request.Body);
            var body = await reader.ReadToEndAsync();
            if (body.Length is 0 or > 8192)
            {
                return BadRequest();
            }

            using var doc = JsonDocument.Parse(body);
            var payload = doc.RootElement.Clone();
            await _login.SendInputAsync(id, payload);
            return new JsonResult(new { ok = true });
        }
        catch (JsonException)
        {
            return BadRequest();
        }
        catch (LoginUnavailableException ex)
        {
            return new JsonResult(new { ok = false, error = ex.Message }) { StatusCode = 502 };
        }
    }

    public async Task<IActionResult> OnPostSmsAsync(string? id)
    {
        Id = id;
        if (string.IsNullOrWhiteSpace(Id))
        {
            return RedirectToPage("/Xunlei");
        }

        if (string.IsNullOrWhiteSpace(Code))
        {
            ModelState.AddModelError(string.Empty, "请输入短信验证码。");
            await RefreshAsync();
            return Page();
        }

        try
        {
            await _login.SubmitSmsAsync(Id, Code.Trim());
            return RedirectToPage("/XunleiLogin", new { id = Id });
        }
        catch (LoginUnavailableException ex)
        {
            Error = ex.Message;
            await RefreshAsync();
            return Page();
        }
    }

    public async Task<IActionResult> OnPostCancelAsync(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            await _login.CancelAsync(id);
        }

        return RedirectToPage("/Xunlei");
    }

    private async Task RefreshAsync()
    {
        FeishuEnabled = await _feishu.IsConfiguredAsync();
        try
        {
            Status = await _login.RefreshAsync(Id!);
            if (Status.Status == "failed")
            {
                Error = Status.Error;
            }

            // 交互式登录页由内嵌浏览器视图自行刷新状态，不做整页重载。
            ShouldRefresh = Status.Status is "starting" or "submitting";
        }
        catch (LoginUnavailableException ex)
        {
            Error = ex.Message;
            ShouldRefresh = false;
        }
    }
}
