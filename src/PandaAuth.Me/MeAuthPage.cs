using Microsoft.AspNetCore.Antiforgery;
using System.Net;
namespace PandaAuth.Me;

/// <summary>Script-free branded authentication status document; all variable text is encoded.</summary>
public static class MeAuthPage
{
    public const string DocumentTitle = "PandaAuth 账户中心 | Panda Labs";
    public static string Render(string title, IEnumerable<string> messages, bool returnToAccount, string? businessReturn = null, string? actionLabel = null, string pathBase = "",
        AntiforgeryTokenSet? registration = null, string? loginHref = null)
    {
        var paragraphs = string.Concat(messages.Select(message => "<p>" + WebUtility.HtmlEncode(message) + "</p>"));
        var href = pathBase + (returnToAccount ? "/me/" : "/me/sign-in");
        if (!returnToAccount && businessReturn is not null)
            href += "?returnUrl=" + Uri.EscapeDataString(pathBase + LoginReturnUrl.Sanitize(businessReturn));
        var action = actionLabel ?? (returnToAccount ? "返回账户中心" : "继续登录");
        var registerForm = registration is null ? "" : $"""
<form method="post" action="{WebUtility.HtmlEncode(pathBase)}/me/register">
<input type="hidden" name="{WebUtility.HtmlEncode(registration.FormFieldName)}" value="{WebUtility.HtmlEncode(registration.RequestToken)}">
<button type="submit">注册账号</button>
</form>
""";
        return $$"""
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="referrer" content="no-referrer"><title>{{DocumentTitle}}</title>
<style>
:root{color-scheme:light;font-family:system-ui,sans-serif;background:#f7f8fa;color:#20262e}
*{box-sizing:border-box}body{margin:0;min-height:100svh;display:grid;place-items:center;padding:clamp(1rem,5vw,4rem)}main{width:100%;max-width:24rem;margin:0;background:white;border:1px solid #dce1e6;border-radius:1rem;padding:clamp(1.25rem,5vw,2.5rem);overflow-wrap:anywhere}
img{display:block;width:15rem;max-width:100%;height:auto;margin-bottom:2rem}h1{font-size:1.5rem;line-height:1.35}p{line-height:1.7}a,button{display:inline-block;margin-top:1rem;padding:.75rem 1rem;color:inherit;border:1px solid currentColor;border-radius:.5rem;text-underline-offset:.2em}a:focus-visible,button:focus-visible{outline:3px solid Highlight;outline-offset:4px}
</style></head><body><main aria-labelledby="status-title"><img src="{{WebUtility.HtmlEncode(pathBase)}}/me/pandaauth-logo-horizontal.png" alt="PandaAuth"><h1 id="status-title" tabindex="-1" autofocus>{{WebUtility.HtmlEncode(title)}}</h1>
{{paragraphs}}<a href="{{WebUtility.HtmlEncode(loginHref ?? href)}}">{{WebUtility.HtmlEncode(action)}}</a>{{registerForm}}</main></body></html>
""";
    }
}
