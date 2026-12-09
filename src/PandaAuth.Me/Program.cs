using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Client;
using OpenIddict.Client.AspNetCore;
using PandaAuth.Me;
using PandaAuth.Me.Infrastructure.Security;
using PandaAuth.Shared;
using static OpenIddict.Abstractions.OpenIddictConstants;

var builder = WebApplication.CreateBuilder(args);
var publicAccounts = builder.Configuration.GetValue<bool>("Auth:PublicAccounts");
var accountRegistrationEnabled = publicAccounts && builder.Environment.IsDevelopment() &&
    builder.Configuration.GetValue<bool>("AccountCenter:RegistrationEnabled");
var accountPathBase = publicAccounts ? "/public" : "";
var accountCookie = publicAccounts ? "PandaAuth.Me.Public" : "PandaAuth.Me";

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    TenantForwardedHeaders.Configure(options, builder.Configuration);
});

// 防伪 Cookie 恒 Secure（生产），与上方会话 Cookie 的 Always 约束一致：防伪令牌不落明文。
// 但 Antiforgery 对 Always 是服务端 fail-closed——非 SSL 请求直接抛 InvalidOperationException
// （DefaultAntiforgery.CheckSSLConfig），/me/api/antiforgery 与 /me/api/logout 都会 500，
// 且后者不会被 AntiforgeryValidationException 的 catch 接住。本地开发是 launchSettings 直连
// http://localhost:9007（无 TLS），无条件 Always 会打断登出链路，故仅非 Development 环境收紧；
// 生产容器为 ASPNETCORE_ENVIRONMENT=Production，且经 Caddy TLS 反代（X-Forwarded-Proto 还原 https）。
// 行为由 AntiforgeryCookieSecurePolicyTests 钉住。
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-XSRF-Token";
    if (publicAccounts) options.Cookie.Name = "PandaAuth.Me.Public.Antiforgery";
    if (!builder.Environment.IsDevelopment())
    {
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    }
});
builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = OpenIddictClientAspNetCoreDefaults.AuthenticationScheme;
    })
    .AddCookie(options =>
    {
        options.Cookie.Name = accountCookie;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.Path = accountPathBase + "/me";
        // 时效：不沿用 ASP.NET Core 默认的「14 天滑动过期」——这枚 Cookie 里装着 refresh_token
        // （IDP 侧有效期 14 天），默认值等于把一枚长期凭据长期留在浏览器上。收紧为
        // 「闲置 8 小时过期、有活动即滑动续期」：这是安全与免重复登录之间的取舍——
        // 闲置超过 8 小时需重新登录（可接受），连续使用的人不会被中途打断。
        // 注意这只是浏览器侧时效；令牌本身的有效期由 IDP 与登出撤销另行约束，不由此值决定。
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = async context =>
        {
            var linkedSid = context.Principal?.FindFirstValue(PandaAuthClaims.SsoSessionId);
            if (!Guid.TryParseExact(linkedSid, "N", out _))
            {
                context.RejectPrincipal();
                return;
            }
            var lifecycle = context.HttpContext.RequestServices.GetRequiredService<MeSessionLifecycle>();
            var identity = context.Principal?.Identity as ClaimsIdentity;
            if (identity is not null)
            {
                if (!MeSessionLifecycle.TryGetSessionId(context.Principal, out _))
                {
                    if (!MeSessionLifecycle.TryCreateLegacySessionId(context.Principal, context.Properties, out var legacySessionId))
                    {
                        context.RejectPrincipal();
                        return;
                    }
                    identity.AddClaim(new Claim(MeSessionLifecycle.SessionIdClaimType, legacySessionId));
                    context.ShouldRenew = true;
                }
                var hasStartedAtClaim = context.Principal?.FindFirst(MeSessionLifecycle.StartedAtClaimType) is not null;
                if (!MeSessionLifecycle.TryGetSessionStartedAt(context.Principal, context.Properties, out var startedAt))
                {
                    context.RejectPrincipal();
                    return;
                }
                if (!hasStartedAtClaim)
                {
                    identity.AddClaim(new Claim(MeSessionLifecycle.StartedAtClaimType,
                        startedAt.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    context.ShouldRenew = true;
                }
            }
            var absoluteExpired = MeSessionLifecycle.IsAbsoluteExpired(context.Principal, DateTimeOffset.UtcNow);
            var remote = context.HttpContext.RequestServices.GetRequiredService<SessionStateClient>();
            if (absoluteExpired)
            {
                if (MeSessionLifecycle.TryGetSessionId(context.Principal, out var expiredSid))
                    await remote.RevokeAsync(expiredSid, context.HttpContext.RequestAborted);
                context.RejectPrincipal();
            }
            else if (lifecycle.IsRevoked(context.Principal, context.Properties)
                || (MeSessionLifecycle.TryGetSessionId(context.Principal, out var sid)
                    && await remote.IsRevokedAsync(sid, context.HttpContext.RequestAborted))
                || await remote.IsLoginRevokedAsync(linkedSid!, context.HttpContext.RequestAborted))
            {
                context.RejectPrincipal();
            }

            return;
        };
    });

// 会话 Cookie、防伪令牌由 DataProtection 保护；OIDC state 使用独立客户端密钥。
// Auth:DataProtectionKeyPath 非空时持久化密钥环（生产由 compose 注入卷路径），
// 容器重建后既有登录态不失效；默认空串 = 临时密钥，仅限开发环境。
// 应用名固定为 PandaAuth.Me：不同服务不共用密钥环，各服务的卷本就独立。
var dataProtectionKeyPath = builder.Configuration["Auth:DataProtectionKeyPath"];
(EncryptingCredentials Encryption, SigningCredentials Signing)? clientCredentials = null;
if (string.IsNullOrWhiteSpace(dataProtectionKeyPath) && !builder.Environment.IsDevelopment())
    throw new InvalidOperationException("非开发环境必须配置 Auth:DataProtectionKeyPath 持久目录。");
if (!string.IsNullOrWhiteSpace(dataProtectionKeyPath))
{
    // 路径必须已存在：生产由 compose 命名卷挂载保证；不存在即说明「配置路径与卷挂载点不一致」，
    // 此时绝不能静默创建到容器临时层（密钥随容器重建即丢），必须失败关闭。
    // PersistKeysToFileSystem 自身会静默创建缺失目录且不告警，故守卫必须显式。
    if (!Directory.Exists(dataProtectionKeyPath))
    {
        throw new InvalidOperationException(
            $"DataProtection 密钥目录不存在：{dataProtectionKeyPath}（生产应由 compose 命名卷挂载到该路径）");
    }

    builder.Services
        .AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeyPath))
        .SetApplicationName(accountCookie);
    clientCredentials = ClientKeys.LoadOrCreate(dataProtectionKeyPath);
}

builder.Services.AddAuthorization();
builder.Services.AddHealthChecks();
builder.Services.AddHttpClient(MeProfileEndpoints.ClientName, client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
// Revocations must remain visible across cookie validation and logout request scopes.
builder.Services.AddSingleton<MeSessionLifecycle>();
builder.Services.AddSingleton<MeLogoutProof>();

// IDP 侧取值集中取出：OpenIddict 客户端注册与登出撤销客户端共用同一组配置，避免两份事实源。
var issuer = new Uri(builder.Configuration["Auth:Issuer"] ?? "http://localhost:9004/");
var sessionStateBase = builder.Configuration["Auth:IdpInternalBaseAddress"] ?? "http://127.0.0.1:9004/";
if (!builder.Environment.IsDevelopment())
{
    var productionIssuer = builder.Configuration["Auth:Issuer"]?.Trim();
    if (string.IsNullOrWhiteSpace(productionIssuer)
        || string.Equals(productionIssuer, "http://localhost:9004/", StringComparison.OrdinalIgnoreCase)
        || !Uri.TryCreate(productionIssuer, UriKind.Absolute, out var parsedIssuer)
        || parsedIssuer.Scheme != Uri.UriSchemeHttps)
        throw new InvalidOperationException("Auth:Issuer 缺失、格式无效或不是绝对 HTTPS URI（生产必须注入真实 issuer）。");
    if (string.IsNullOrWhiteSpace(builder.Configuration["Auth:IdpInternalBaseAddress"])
        || string.Equals(sessionStateBase.TrimEnd('/'), "http://127.0.0.1:9004", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Auth:IdpInternalBaseAddress 缺失或仍是开发默认值（生产须注入 Server 内部地址）。");
    if (!Uri.TryCreate(sessionStateBase, UriKind.Absolute, out var parsedInternal)
        || (parsedInternal.Scheme != Uri.UriSchemeHttp && parsedInternal.Scheme != Uri.UriSchemeHttps))
        throw new InvalidOperationException("Auth:IdpInternalBaseAddress 必须是绝对 HTTP(S) URI。");
    if (string.IsNullOrWhiteSpace(builder.Configuration["Auth:SessionState:ClientSecret"]))
        throw new InvalidOperationException("缺少 Auth:SessionState:ClientSecret 配置（生产必须注入 Me 专用会话 API 密钥）。");
}
var clientId = builder.Configuration["Auth:ClientId"] ?? "me-web";
if (publicAccounts && (clientId == "me-web" || issuer.OriginalString != "https://auth.pandacloud.cc/" ||
    builder.Configuration.GetValue<bool>("Auth:TenantRouting:Enabled")))
    throw new InvalidOperationException("Public accounts require a distinct client on the registered platform issuer.");
// 机密客户端密钥失败关闭：缺失/为空即拒绝启动，不回退明文默认值（与 server 侧 Seeder 行为对齐）。
var clientSecret = builder.Configuration["Auth:ClientSecret"];
if (string.IsNullOrWhiteSpace(clientSecret))
{
    throw new InvalidOperationException("缺少 Auth:ClientSecret 配置（me-web 为机密客户端，密钥须由部署环境注入）。");
}

// 实例默认返回地址通过部署配置提供。留空时会话返回 null，界面隐藏返回链接。
var portalHomeUrl = builder.Configuration["Auth:AppHomeUrl"];
if (string.IsNullOrWhiteSpace(portalHomeUrl))
{
    portalHomeUrl = null;
}
else if (!Uri.TryCreate(portalHomeUrl, UriKind.Absolute, out var portalHome) || portalHome.Scheme != Uri.UriSchemeHttps)
{
    throw new InvalidOperationException("Auth:AppHomeUrl 须为绝对 HTTPS URL。");
}
// 链接文案（可选,默认「返回应用」）：部署语境各异（租户门户/组织入口/工作台），可配不可滥——
// 纯文本、长度上限 32，渲染走 React 文本节点（自动转义,无注入面）。
var portalHomeLabel = builder.Configuration["Auth:AppHomeLabel"]?.Trim()
    ?? builder.Configuration["Auth:PortalHomeLabel"]?.Trim() ?? "";
if (portalHomeLabel.Length > 32)
{
    throw new InvalidOperationException("Auth:AppHomeLabel（或弃用别名 Auth:PortalHomeLabel）超过 32 字符；请修正或移除该配置。");
}

// 租户主机校验总开关：默认关闭，与服务端/Auth Admin 同一发布节奏（ADR-090 卫生批迁移至规范主机解析）。
var tenantRoutingEnabled = builder.Configuration.GetValue<bool>("Auth:TenantRouting:Enabled");

// 登出撤销客户端。超时取值的读取与校验都在 AddTokenRevocation 内、启动期完成——
// 不能留给 AddHttpClient 的 configure 委托（它只在解析该类型时才执行，见该方法的注释）。
builder.Services.AddTokenRevocation(builder.Configuration, new TokenRevocationOptions(issuer, clientId, clientSecret));
builder.Services.AddHttpClient("session-state", client =>
{
    client.BaseAddress = new Uri(sessionStateBase);
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddSingleton(services => new SessionStateClient(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("session-state"),
    services.GetRequiredService<IConfiguration>()));
builder.Services.AddHttpClient(MeSessionValidator.ClientName, client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IMeSessionRefresher, MeSessionRefresher>();
builder.Services.AddSingleton<MeSessionValidator>();
AccountCatalogue.Configure(builder, publicAccounts);

builder.Services.AddOpenIddict()
    .AddClient(options =>
    {
        options.AllowAuthorizationCodeFlow();
        options.AllowRefreshTokenFlow();

        // me 是 BFF：令牌保存在 DataProtection 保护的会话 Cookie 中（回调处显式 StoreTokens），
        // 不使用 OpenIddict 的服务端令牌存储，故无需注册 OpenIddict core 服务。
        // 不禁用则挑战阶段（生成 state 令牌）会抛 InvalidOperationException
        // （「The core services must be registered when enabling the OpenIddict client feature」），
        // 使 /me/login 直接 500——登录入口完全不可用，而非降级。
        options.DisableTokenStorage();

        if (clientCredentials is { } credentials)
        {
            options.AddEncryptionCredentials(credentials.Encryption);
            options.AddSigningCredentials(credentials.Signing);
        }
        else
        {
            options.AddEphemeralEncryptionKey();
            options.AddEphemeralSigningKey();
        }
        options.UseSystemNetHttp();
        options.UseAspNetCore()
            .EnableRedirectionEndpointPassthrough()
            .EnablePostLogoutRedirectionEndpointPassthrough()
            .EnableErrorPassthrough();

        // 第一方客户端（me-web，机密 + PKCE），由 panda-auth-server 的 Seeder 预置。
        var registration = new OpenIddictClientRegistration
        {
            ProviderName = "pandaauth",
            Issuer = issuer,
            ClientId = clientId,
            ClientSecret = clientSecret,
            Scopes =
            {
                OpenIddictConstants.Scopes.OpenId,
                OpenIddictConstants.Scopes.Profile,
                OpenIddictConstants.Scopes.Email,
                OpenIddictConstants.Scopes.Roles,
                OpenIddictConstants.Scopes.OfflineAccess,
            },
            // 实际回调路由为 /me/callback/login/{provider}（Caddy 以 /me 路径反代），默认值须带 /me 前缀。
            // 相对 URI 按请求的 host/scheme 解析，开发与生产同值可用；此处为硬编码，不存在按环境注入的通路。
            RedirectUri = publicAccounts ? new Uri(issuer, "/public/me/callback/login/pandaauth")
                : new Uri("me/callback/login/pandaauth", UriKind.Relative),
            // post-logout 回调必须是专用路径：/me/ 本身会被 OpenIddict 客户端拦截做登出回调提取，
// 无参数的普通导航也被当作无 state 的回调以 400 拒绝（2026-10-01 实测，t0000 同病）。
PostLogoutRedirectUri = publicAccounts ? new Uri(issuer, "/public/me/callback/logout/pandaauth")
    : new Uri("me/callback/logout/pandaauth", UriKind.Relative),
        };
        if (builder.Configuration.GetValue<bool>("Profile:Enabled"))
            registration.Scopes.UnionWith([ProfileScopes.Read, ProfileScopes.Write]);
        options.AddRegistration(registration);

        options.AddEventHandler<OpenIddictClientEvents.ProcessChallengeContext>(descriptor =>
            descriptor.UseInlineHandler(context =>
            {
                context.Issuer = TenantOidcRouting.ResolveIssuer(
                    context.Transaction.GetHttpRequest()
                        ?? throw new InvalidOperationException("OpenIddict challenge is missing the current HTTP request."), issuer);
                return default;
            }));
    });

var app = builder.Build();
if (clientCredentials is null)
    app.Logger.LogWarning("Development 使用临时客户端密钥；重启会使在途登录 state 失效。");

// Native document logout must preserve a truthful terminal even if the IdP handoff throws.
// Keep Set-Cookie from any completed local clear; do not affect JSON/AJAX exception behavior.
app.Use(async (context, next) =>
{
    try {await next(context);}
    catch (Exception exception) when (IsNativeLogoutForm(context) && !context.Response.HasStarted)
    {
        context.Response.Headers.Remove("Location");
        context.Response.ContentLength = null;
        app.Logger.LogError(new EventId(4601, "NativeLogoutHandoffFailed"),
            "Native logout handoff failed ({ExceptionType}); inspect session status before retrying.", exception.GetType().Name);
        await LogoutFailure(context, StatusCodes.Status500InternalServerError,
            "退出交接未完成。请核实本应用与身份中心的当前登录状态。").ExecuteAsync(context);
    }
});

// Legacy host-network runtime trusts loopback; tenant bridge runtime trusts only its exact Docker gateway.
app.UseForwardedHeaders(app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value);
if (publicAccounts)
{
    app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/public/me"))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await next();
    });
    app.UsePathBase("/public");
}


// 必须显式声明且排在 UseForwardedHeaders 之后：最小托管会把认证/授权中间件自动插到管线最前，
// 那样 OpenIddict 客户端在处理 /me/callback 时看到的还是还原前的 http scheme，
// 与注册的 https RedirectUri 不匹配 → EndpointType=Unknown → 回调 500
// （与 admin 仓 Program.cs 的显式模式对齐）。
app.UseAuthentication();
app.UseMiddleware<TenantHostContextMiddleware>();
// A top-level logout must stop on missing admission, never challenge into login.
app.Use(async (context, next) =>
{
    if (IsNativeLogoutForm(context) && context.User.Identity?.IsAuthenticated != true)
    {
        await LogoutFailure(context, StatusCodes.Status401Unauthorized,
            "当前登录状态无法完成退出，请明确选择后续操作。").ExecuteAsync(context);
        return;
    }
    await next(context);
});
app.UseAuthorization();

app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseStaticFiles();

// 登录：challenge 到同域 IDP（用户看到 PandaAuth 统一登录页）。
// returnUrl 是查询串里的用户输入，登录后会直接成为跳转目标——不经校验即是开放重定向。
// 校验规则与理由集中在 LoginReturnUrl（可单测），此处不重复判定。
app.MapGet("/me/login", (HttpContext context) =>
{
    if (context.Request.Query["returnUrl"].Count > 1)
        return Results.Content(MeAuthPage.Render("登录未完成", ["登录来源无效，请明确选择后续操作。"], true, pathBase: accountPathBase),
            "text/html; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
    var returnUrl = context.Request.Query["returnUrl"].ToString();
    if (publicAccounts && returnUrl.StartsWith("/public/me", StringComparison.Ordinal))
        returnUrl = returnUrl["/public".Length..];
    if (context.Request.Query.ContainsKey("error"))
        return Results.Content(MeAuthPage.Render("登录未完成", ["身份中心未完成本次登录，请明确选择重试。"],
            false, returnUrl, "重试登录", accountPathBase), "text/html; charset=utf-8");
    if (accountRegistrationEnabled && context.Request.Query["continue"] != "1")
    {
        var token = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Content(MeAuthPage.Render("账户中心", [], false, returnUrl, "继续登录", accountPathBase,
            token, accountPathBase + "/me/login?continue=1&returnUrl=" + Uri.EscapeDataString(LoginReturnUrl.Sanitize(returnUrl))),
            "text/html; charset=utf-8");
    }
    return Results.Challenge(new AuthenticationProperties { RedirectUri = accountPathBase + LoginReturnUrl.Sanitize(returnUrl) });
}).AllowAnonymous();

app.MapPost("/me/register", async (HttpContext context, IAntiforgery antiforgery) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (!accountRegistrationEnabled) return Results.NotFound();
    try { await antiforgery.ValidateRequestAsync(context); }
    catch (AntiforgeryValidationException) { return Results.BadRequest(); }

    var properties = new AuthenticationProperties { RedirectUri = "/public/me/" };
    properties.SetParameter(PandaAuthPublicRegistration.IntentParameter, PandaAuthPublicRegistration.IntentValue);
    return Results.Challenge(properties);
}).AllowAnonymous();

// OIDC 回调：复制身份与令牌到本服务会话 Cookie。
app.MapGet("/me/callback/login/{provider}", async (HttpContext context) =>
{
    var result = await context.AuthenticateAsync(OpenIddictClientAspNetCoreDefaults.AuthenticationScheme);
    if (result is not { Succeeded: true } || result.Principal is null)
    {
        return Results.Content(MeAuthPage.Render("登录未完成", ["未能确认本次登录结果，请明确选择重试。"], false, pathBase: accountPathBase), "text/html; charset=utf-8");
    }

    if (!TenantHostContext.TryValidate(context, result.Principal, out _, tenantRoutingEnabled))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Results.Content(
            $"<!doctype html><html lang=\"zh\"><meta charset=\"utf-8\"><title>{MeAuthPage.DocumentTitle}</title>" +
            "<body style=\"font-family:system-ui;padding:3rem\">租户入口与登录上下文不匹配。</body></html>",
            "text/html; charset=utf-8");
    }

    var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
    identity.AddClaim(new Claim(Claims.Subject, result.Principal.GetClaim(Claims.Subject) ?? string.Empty));
    var name = result.Principal.GetClaim(Claims.Name);
    if (!string.IsNullOrEmpty(name))
    {
        identity.AddClaim(new Claim(Claims.Name, name));
    }
    var email = result.Principal.GetClaim(Claims.Email);
    if (!string.IsNullOrEmpty(email))
    {
        identity.AddClaim(new Claim(Claims.Email, email));
    }
    var nickname = result.Principal.GetClaim(PandaAuthClaims.Nickname);
    if (!string.IsNullOrEmpty(nickname))
    {
        identity.AddClaim(new Claim(PandaAuthClaims.Nickname, nickname));
    }
    foreach (var claimType in new[] { PandaAuthClaims.TenantId, PandaAuthClaims.TenantHost, PandaAuthClaims.SsoSessionId })
    {
        var value = result.Principal.GetClaim(claimType);
        if (!string.IsNullOrEmpty(value))
        {
            identity.AddClaim(new Claim(claimType, value));
        }
    }
    identity.AddClaims(result.Principal.FindAll(Claims.Role));

    // OpenIddict 返回的 AT 使用 backchannel_access_token；自有票据统一写 SessionTokens 的键。
    // 旧版可能只保存 RT，会话校验可经真实刷新补齐 AT，避免升级后强迫有效会话重新登录。
    var properties = new AuthenticationProperties();
    var linkedSid = identity.FindFirst(PandaAuthClaims.SsoSessionId)?.Value;
    if (!Guid.TryParseExact(linkedSid, "N", out _)) return Results.StatusCode(403);
    identity.AddClaim(new Claim(MeSessionLifecycle.SessionIdClaimType, MeSessionLifecycle.NewSessionId()));
    identity.AddClaim(new Claim(MeSessionLifecycle.StartedAtClaimType, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
    var refreshToken = result.Properties.GetTokenValue(SessionTokens.RefreshTokenName);
    var tokens = new List<AuthenticationToken>();
    var accessToken = result.Properties.GetTokenValue("backchannel_access_token");
    if (accessToken is not null)
    {
        tokens.Add(new AuthenticationToken { Name = SessionTokens.AccessTokenName, Value = accessToken });
    }
    if (refreshToken is not null)
    {
        tokens.Add(new AuthenticationToken { Name = SessionTokens.RefreshTokenName, Value = refreshToken });
    }
    properties.StoreTokens(tokens);

    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), properties);
    // 挑战阶段经 LoginReturnUrl.Sanitize 校验的 RedirectUri 随 state 令牌往返（加密签名，可信），
    // 在此回跳原始目标；缺失时回退首页。
    return Results.Redirect(
        string.IsNullOrEmpty(result.Properties?.RedirectUri) ? accountPathBase + LoginReturnUrl.Fallback : result.Properties!.RedirectUri!);
});

// 退出：撤销 Cookie 中的 IDP 令牌 → 清本服务会话 → RP 发起 end-session（IDP 统一单点登出）。
app.MapPost("/me/api/logout", async (HttpContext context, IAntiforgery antiforgery, TokenRevocationClient revocationClient, MeSessionLifecycle sessionLifecycle, SessionStateClient sessionStateClient) =>
{
    try
    {
        await antiforgery.ValidateRequestAsync(context);
    }
    catch (AntiforgeryValidationException)
    {
        return IsNativeLogoutForm(context)
            ? LogoutFailure(context, StatusCodes.Status400BadRequest, "退出请求已失效，请重新发起。")
            : Results.BadRequest();
    }

    // 撤销必须排在 SignOutAsync 之前：Cookie 一清，票据里的令牌就再也取不回来了。
    // 取法与回调侧写入对称（SessionTokens.Read）；未登录或票据无令牌时得到 (null, null)，
    // 撤销客户端会跳过、不发请求。撤销失败只记 warning，不阻断下面的登出。
    var session = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    var (accessToken, refreshToken) = SessionTokens.Read(session);

    if (MeSessionLifecycle.TryGetSessionId(session.Principal ?? context.User, out var sessionId))
    {
        try
        {
            if (!publicAccounts && context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>(PandaAuthSessionApi.SharedLogoutEnabled))
                    await sessionStateClient.RevokeLoginAsync(context.User.FindFirstValue(PandaAuthClaims.SsoSessionId)!, context.RequestAborted);
            await sessionStateClient.RevokeAsync(sessionId, context.RequestAborted);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return IsNativeLogoutForm(context)
                ? LogoutFailure(context, StatusCodes.Status503ServiceUnavailable, "会话撤销服务暂不可用。")
                : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "会话撤销服务不可用");
        }
    }
    sessionLifecycle.Revoke(session.Principal ?? context.User, session.Properties);
    await revocationClient.RevokeAsync(
        accessToken,
        refreshToken,
        context.RequestAborted,
        TenantOidcRouting.ResolveIssuer(context.Request, issuer));

    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    context.Response.Cookies.Append(MeLogoutProof.CookieName,
        context.RequestServices.GetRequiredService<MeLogoutProof>().Create(DateTimeOffset.UtcNow),
        LogoutProofOptions(context));
    return Results.SignOut(
        new AuthenticationProperties { RedirectUri = accountPathBase + "/me/signed-out" },
        [OpenIddictClientAspNetCoreDefaults.AuthenticationScheme]);
});

static CookieOptions LogoutProofOptions(HttpContext context)
{
    var options = MeLogoutProof.CookieOptions;
    options.Path = context.Request.PathBase + options.Path;
    return options;
}

static bool IsNativeLogoutForm(HttpContext context) =>
    context.Request.Path == "/me/api/logout" && context.Request.HasFormContentType &&
    context.Request.Headers["X-Requested-With"] != "XMLHttpRequest";

static IResult LogoutFailure(HttpContext context, int status, string detail)
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'none'; frame-ancestors 'none'";
    return Results.Content(MeAuthPage.Render("退出未完成", [detail,
        "当前会话未确认已注销。请返回账户中心重新发起退出；此页面不会自动重试。"], true, pathBase: context.Request.PathBase.Value ?? ""),
        "text/html; charset=utf-8", statusCode: status);
}

app.MapGet("/me/signed-out", (HttpContext context, MeLogoutProof proof) =>
{
    var confirmed = proof.Validate(context.Request.Cookies[MeLogoutProof.CookieName], DateTimeOffset.UtcNow,
        context.User.Identity?.IsAuthenticated == true);
    context.Response.Cookies.Delete(MeLogoutProof.CookieName, LogoutProofOptions(context));
    context.Response.Headers.CacheControl = "no-store";
    return Results.Content(MeAuthPage.Render("退出状态", [
        confirmed ? "本应用的本地会话已清除。" : "本应用的本地退出结果未确认。",
        "身份中心及关联应用的退出结果未确认。",
        "如需重新进入账户中心，请明确选择继续登录。"], false, pathBase: accountPathBase), "text/html; charset=utf-8");
}).AllowAnonymous();
app.MapGet("/me/callback/logout/{provider}", () => Results.Redirect(accountPathBase + "/me/signed-out")).AllowAnonymous();

// 会话查询（SPA 用）：未登录 401，前端引导跳 /me/login。
app.MapGet("/me/api/session", async (HttpContext context, MeSessionValidator validator) =>
{
    if (context.User.Identity?.IsAuthenticated != true)
    {
        return Results.Unauthorized();
    }

    if (await validator.ValidateAsync(context, TenantOidcRouting.ResolveIssuer(context.Request, issuer), context.RequestAborted) is { } failure) return failure;
    return Results.Ok(new
    {
        subject = context.User.FindFirst(Claims.Subject)?.Value,
        name = context.User.FindFirst(Claims.Name)?.Value,
        email = context.User.FindFirst(Claims.Email)?.Value,
        nickname = context.User.FindFirst(PandaAuthClaims.Nickname)?.Value,
        roles = context.User.FindAll(Claims.Role).Select(claim => claim.Value).ToArray(),
        appHomeUrl = portalHomeUrl,
        appHomeLabel = portalHomeLabel.Length == 0 ? null : portalHomeLabel,
        profileEditingEnabled = app.Configuration.GetValue<bool>("Profile:Enabled"),
        publicAccounts,
        catalogueEnabled = app.Services.GetService<AccountCatalogue>() is not null,
    });
});

app.MapGet("/me/api/antiforgery", (HttpContext context, IAntiforgery antiforgery) =>
{
    var tokens = antiforgery.GetAndStoreTokens(context);
    return Results.Ok(new { token = tokens.RequestToken });
});

app.MapHealthChecks("/me/healthz");
app.MapMeProfile(issuer);
AccountCatalogue.Map(app, issuer);

// SPA 回退：/me 下非文件路径一律返回 index.html。
// SPA 入口 no-store：部署轮换后浏览器不得沿用旧前端（带哈希的静态资源仍可长缓存）。
app.MapFallbackToFile("/me/{*path:nonfile}", "me/index.html", new Microsoft.AspNetCore.Builder.StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-store"
});

app.Run();

// 供测试工程以 WebApplicationFactory<Program> 启动真实应用（top-level statements 生成的
// Program 默认 internal）。必须位于 app.Run() 之后：类型声明之后的顶层语句是编译错误。
public partial class Program { }
