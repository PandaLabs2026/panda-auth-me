using System.Security.Claims;
using PandaAuth.Shared;

namespace PandaAuth.Me;

/// <summary>校验 PandaAuth Me 当前请求主机与会话中的租户声明是否一致。</summary>
/// <remarks>
/// 规范租户主机是 t####-auth.sNNN.pandacloud.cc；旧式后缀形态已随 ADR-061 退役
/// （其推导分支于 ADR-090 卫生批 2026-10-24 移除，本文件迁移至共享解析器，与 Auth Admin 同构）。
/// 启用校验后，仅对规范 PandaAuth 租户主机比对租户标识和主机名两项声明。
/// 本机地址、非规范主机和其他产品主机跳过这一项租户校验。
/// 总开关 Auth:TenantRouting:Enabled 默认 false，与服务端/Admin 保持同一发布节奏。
/// </remarks>
public static class TenantHostContext
{
    public static bool TryValidate(
        HttpContext context, ClaimsPrincipal principal, out string? reason, bool enabled = true)
    {
        reason = null;
        if (!enabled) return true;

        var host = context.Request.Host.Host;
        if (IsLocalHost(host)) return true;

        // 共享解析器还识别其他产品的租户主机，此处只校验 PandaAuth。
        if (!TenantCanonicalHost.TryParse(host, out var tenantId, out var product, out _) ||
            product != TenantProduct.PandaAuth)
        {
            return true;
        }

        var claimTenant = principal.FindFirstValue(PandaAuthClaims.TenantId);
        var claimHost = principal.FindFirstValue(PandaAuthClaims.TenantHost);
        if (!string.Equals(claimTenant, tenantId.Value, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(claimHost, host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
        {
            reason = TenantContextErrors.ContextMismatch;
            return false;
        }

        return true;
    }

    public static bool IsLocalHost(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("[::1]", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
}

/// <summary>已登录请求的租户主机边界；总开关关闭时保持既有单租户行为。</summary>
public sealed class TenantHostContextMiddleware(RequestDelegate next, IConfiguration configuration)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (IsAnonymousEntry(context.Request.Path) ||
            context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }

        if (configuration.GetValue<bool>("Auth:TenantRouting:Enabled") &&
            !TenantHostContext.TryValidate(context, context.User, out var reason, enabled: true))
        {
            context.Response.StatusCode = reason == TenantContextErrors.UnknownHost
                ? StatusCodes.Status421MisdirectedRequest
                : StatusCodes.Status403Forbidden;
            return;
        }

        await next(context);
    }

    private static bool IsAnonymousEntry(PathString path) =>
        path.StartsWithSegments("/me/login") ||
        path.StartsWithSegments("/me/callback/login");
}
