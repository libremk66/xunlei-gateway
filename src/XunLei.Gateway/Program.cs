using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using XunLei.Cloud;
using XunLei.Cloud.IServices;
using XunLei.Cloud.Models;
using XunLei.Gateway.Models;
using XunLei.Gateway.Services;

var contentRoot = Directory.GetCurrentDirectory();
var devWebRoot = Path.Combine(contentRoot, "src", "XunLei.Gateway", "wwwroot");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = contentRoot,
    // 本地从仓库根目录启动时用 src/.../wwwroot；发布/容器里用默认 wwwroot。
    WebRootPath = Directory.Exists(devWebRoot) ? devWebRoot : "wwwroot",
});

static string Env(string key) => Environment.GetEnvironmentVariable(key)?.Trim() ?? "";

static bool IsLoopback(IPAddress? remote) =>
    remote is not null &&
    (IPAddress.IsLoopback(remote) ||
     (remote.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(remote.MapToIPv4())));

static bool TokenEquals(string? provided, string expected)
{
    if (provided is null)
    {
        return false;
    }

    var left = Encoding.UTF8.GetBytes(provided);
    var right = Encoding.UTF8.GetBytes(expected);
    return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
}

static void TrySetMode(string path, UnixFileMode mode)
{
    if (!OperatingSystem.IsWindows())
    {
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch
        {
            // 目录/文件系统不支持时忽略；权限仍由部署层保证。
        }
    }
}

// password：账号密码登录；token：用浏览器登录后的 access_token（推荐兜底）。
// 未显式设置时自动判断：有 XUNLEI_ACCESS_TOKEN 走 token，否则走 password。
static string DetectAuthMode()
{
    var mode = Env("XUNLEI_AUTH_MODE").ToLowerInvariant();
    return mode switch
    {
        "token" or "password" => mode,
        "" => "token",
        _ => throw new InvalidOperationException("XUNLEI_AUTH_MODE 只能是 password 或 token"),
    };
}

var authMode = DetectAuthMode();

var dataDir = Env("DATA_DIR");
if (string.IsNullOrWhiteSpace(dataDir))
{
    dataDir = Path.Combine(builder.Environment.ContentRootPath, "data");
}
dataDir = Path.GetFullPath(dataDir);
var keysDir = Path.Combine(dataDir, "keys");
Directory.CreateDirectory(dataDir);
Directory.CreateDirectory(keysDir);
TrySetMode(dataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
TrySetMode(keysDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

// 未显式提供环境变量时，首次启动自动生成并持久化到 <data-dir>/secrets。
RuntimeSecrets.Ensure(dataDir);
var gatewayApiKey = Env("GATEWAY_API_KEY");

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir))
    .SetApplicationName("xunlei-gateway");

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AuthorizeFolder("/");
    options.Conventions.AllowAnonymousToPage("/Account/Login");
    options.Conventions.AllowAnonymousToPage("/Setup");
    options.Conventions.AllowAnonymousToPage("/Error");
});

builder.Services.AddSingleton(new AdminStore(dataDir));
builder.Services.AddSingleton(new XunleiSecretStore(dataDir));
builder.Services.AddSingleton<AnalysisCache>();
builder.Services.AddSingleton(sp => new FeishuSettingsStore(
    dataDir,
    sp.GetRequiredService<IDataProtectionProvider>()));
builder.Services.AddSingleton<FeishuConfig>();
builder.Services.AddSingleton<FeishuService>();
builder.Services.AddSingleton<LoginService>();
builder.Services.AddSingleton<TokenRefreshService>();
builder.Services.AddSingleton(new TokenAlertState(dataDir));
builder.Services.AddSingleton(new NotificationStore(dataDir));
builder.Services.AddSingleton(sp => new XunleiRuntimeConfig(
    authMode,
    sp.GetRequiredService<NotificationStore>(),
    sp.GetRequiredService<XunleiSecretStore>(),
    sp.GetRequiredService<IOptions<XunLeiOptions>>(),
    sp.GetRequiredService<ILogger<XunleiRuntimeConfig>>()));
builder.Services.AddHostedService<TokenExpiryMonitor>();
builder.Services.AddHostedService<TaskNotificationMonitor>();
builder.Services.AddHostedService<ServiceHealthMonitor>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/Account/Login";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Cookie.Name = "xunlei_gateway_admin";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    });
builder.Services.AddAuthorization();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("login", opt =>
    {
        opt.PermitLimit = 5;
        opt.Window = TimeSpan.FromMinutes(1);
        opt.QueueLimit = 0;
    });
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownProxies.Add(IPAddress.Loopback);
});

builder.Services.AddXunLeiCloud(p =>
{
    p.AccountClientID = Env("XUNLEI_ACCOUNT_CLIENT_ID");
    p.LoginName = Env("XUNLEI_LOGIN_NAME");
    p.LoginPassword = Env("XUNLEI_LOGIN_PASSWORD");
    var configuredClientId = Env("XUNLEI_CLIENT_ID");
    p.ClientID = string.IsNullOrWhiteSpace(configuredClientId)
        ? "Yd0uSVGrNJhCC2oE"
        : configuredClientId;
    p.DeviceID = Env("XUNLEI_DEVICE_ID");
    p.ClientVersion = string.IsNullOrWhiteSpace(Env("XUNLEI_CLIENT_VERSION"))
        ? "2.9.0"
        : Env("XUNLEI_CLIENT_VERSION");
    p.Algorithms = Env("XUNLEI_ALGORITHMS");

    // 可选：需要走测试环境/镜像时再覆盖
    // p.AccountDomain = Env("XUNLEI_ACCOUNT_DOMAIN");
    // p.PanApiDomain = Env("XUNLEI_PAN_API_DOMAIN");
    // p.PanDomain = Env("XUNLEI_PAN_DOMAIN");
});

if (authMode == "token")
{
    // .NET DI 解析单个服务时取最后一次注册，覆盖 SDK 默认的 AccountService。
    builder.Services.AddSingleton<IAccountService, TokenAccountService>();
}

var app = builder.Build();
var runtimeConfig = app.Services.GetRequiredService<XunleiRuntimeConfig>();
await runtimeConfig.ApplyAtStartupAsync();

app.UseForwardedHeaders();

// SDK/网络异常：API 返回 502；WebUI 只返回通用 500，不吐堆栈。
app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var isApi = context.Request.Path.StartsWithSegments("/api/v1") ||
                    context.Request.Path.StartsWithSegments("/healthz") ||
                    context.Request.Path.StartsWithSegments("/swagger");

        if (!isApi)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Internal Server Error");
            return;
        }

        context.Response.StatusCode = StatusCodes.Status502BadGateway;

        if (exception is XunleiTokenException tokenError)
        {
            app.Logger.LogError(tokenError, "xunlei token 认证失败");
            await context.Response.WriteAsJsonAsync(new
            {
                error = "xunlei_token_invalid",
                message = tokenError.Message,
            });
            return;
        }

        app.Logger.LogError(exception, "xunlei 请求失败");
        await context.Response.WriteAsJsonAsync(new { error = "xunlei_request_failed" });
    });
});

app.UseSwagger();
app.UseSwaggerUI();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// 未配置时直接 503；配置后 /api/v1 还需要 X-API-Key
app.Use(async (ctx, next) =>
{
    var isApi = ctx.Request.Path.StartsWithSegments("/api/v1");

    if (isApi)
    {
        var state = await runtimeConfig.GetStatusAsync();
        if (!state.Configured)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ctx.Response.WriteAsJsonAsync(new
            {
                error = "not_configured",
                required = state.Missing,
            });
            return;
        }
    }

    if (isApi && !string.IsNullOrEmpty(gatewayApiKey))
    {
        if (!ctx.Request.Headers.TryGetValue("X-API-Key", out var provided) ||
            !string.Equals(provided.ToString(), gatewayApiKey, StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(new { error = "unauthorized" });
            return;
        }
    }

    await next();
});

app.MapGet("/api/v1/info", () => Results.Ok(new
{
    service = "xunlei-gateway",
    endpoints = new[]
    {
        "GET  /healthz",
        "GET  /api/v1/info",
        "GET  /api/v1/account",
        "GET  /api/v1/clients",
        "GET  /api/v1/tasks?target=...",
        "POST /api/v1/analyze",
        "POST /api/v1/client-path",
        "POST /api/v1/downloads",
        "POST /api/v1/torrent/magnet",
    },
}));

// .torrent 文件 -> magnet：本地解析 bencode 的 info 字典计算 infohash，不依赖外部服务。
app.MapPost("/api/v1/torrent/magnet", async (HttpContext context) =>
{
    if (!context.Request.HasFormContentType)
    {
        return Results.BadRequest(new { error = "multipart/form-data with a torrent file is required" });
    }

    var form = await context.Request.ReadFormAsync();
    var file = form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
    {
        return Results.BadRequest(new { error = "torrent file is required" });
    }

    if (file.Length > TorrentParser.MaxFileBytes)
    {
        return Results.BadRequest(new { error = "torrent file too large" });
    }

    try
    {
        using var stream = new MemoryStream();
        await file.CopyToAsync(stream);
        var torrent = TorrentParser.Parse(stream.ToArray());
        return Results.Ok(new
        {
            infoHash = torrent.InfoHash,
            name = torrent.Name ?? "",
            magnet = torrent.Magnet,
        });
    }
    catch (TorrentParseException ex)
    {
        return Results.BadRequest(new { error = "invalid_torrent", message = ex.Message });
    }
});

app.MapGet("/healthz", async (XunleiRuntimeConfig runtime) =>
{
    var state = await runtime.GetStatusAsync();
    return Results.Ok(new
    {
        status = "ok",
        configured = state.Configured,
        authMode = state.AuthMode,
        apiKeyEnabled = !string.IsNullOrEmpty(gatewayApiKey),
        missing = state.Missing,
    });
});

// 飞书 sidecar 专用：只接受本机回环 + X-Bridge-Token。
app.MapPost("/internal/feishu/sms", async (
    HttpContext context,
    FeishuSmsRequest request,
    LoginService login) =>
{
    if (!IsLoopback(context.Connection.RemoteIpAddress))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var expected = Env("FEISHU_BRIDGE_TOKEN");
    if (string.IsNullOrWhiteSpace(expected))
    {
        return Results.Json(new { error = "feishu_bridge_not_configured" }, statusCode: 503);
    }

    if (!context.Request.Headers.TryGetValue("X-Bridge-Token", out var provided) ||
        !TokenEquals(provided.ToString(), expected))
    {
        return Results.Json(new { error = "unauthorized" }, statusCode: 401);
    }

    if (string.IsNullOrWhiteSpace(request.Code))
    {
        return Results.BadRequest(new { error = "code is required" });
    }

    // 允许只回复验证码：单账号单 worker，同一时间最多一个等待中的会话。
    var sessionId = request.SessionId?.Trim() ?? "";
    if (string.IsNullOrEmpty(sessionId))
    {
        sessionId = login.GetActiveSmsSessionId();
        if (string.IsNullOrEmpty(sessionId))
        {
            return Results.BadRequest(new { error = "no_active_session" });
        }
    }

    try
    {
        await login.SubmitSmsAsync(sessionId, request.Code);
        var final = await login.WaitForCompletionAsync(sessionId, TimeSpan.FromSeconds(90));
        return Results.Ok(new
        {
            ok = final.Status == "success",
            status = final.Status,
            error = final.Error,
        });
    }
    catch (LoginUnavailableException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (Exception)
    {
        return Results.Json(new { error = "feishu_submit_failed" }, statusCode: 502);
    }
});

// 飞书 sidecar 拉取应用配置：只接受本机回环 + 部署环境的 X-Bridge-Token。
app.MapGet("/internal/feishu/config", async (HttpContext context, FeishuConfig feishuConfig) =>
{
    if (!IsLoopback(context.Connection.RemoteIpAddress))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var expected = feishuConfig.BridgeToken;
    if (string.IsNullOrWhiteSpace(expected))
    {
        return Results.Json(new { error = "feishu_bridge_not_configured" }, statusCode: 503);
    }

    if (!context.Request.Headers.TryGetValue("X-Bridge-Token", out var provided) ||
        !TokenEquals(provided.ToString(), expected))
    {
        return Results.Json(new { error = "unauthorized" }, statusCode: 401);
    }

    var effective = await feishuConfig.ResolveAsync();
    return Results.Json(new
    {
        version = effective.Version,
        app_id = effective.AppId,
        app_secret = effective.AppSecret,
        allowed_open_id = effective.AllowedOpenId,
        api_base = effective.ApiBase,
        configured = effective.IsConfigured,
        source = effective.Source,
    });
});

app.MapControllers();
app.MapRazorPages();

var startupState = await runtimeConfig.GetStatusAsync();
app.Logger.LogInformation(
    "xunlei-gateway starting: authMode={AuthMode}, configured={Configured}, missing={Missing}, apiKeyEnabled={ApiKeyEnabled}, dataDir={DataDir}",
    authMode,
    startupState.Configured,
    string.Join(",", startupState.Missing),
    !string.IsNullOrEmpty(gatewayApiKey),
    dataDir);

app.Run();
