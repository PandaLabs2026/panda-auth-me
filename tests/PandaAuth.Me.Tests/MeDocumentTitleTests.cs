using Xunit;

namespace PandaAuth.Me.Tests;

public class MeDocumentTitleTests
{
    [Theory]
    [InlineData("登录未完成")]
    [InlineData("退出状态")]
    [InlineData("服务暂不可用")]
    public void AuthenticationStatusDocumentsKeepTheRegisteredApplicationTitle(string heading)
    {
        var html = MeAuthPage.Render(heading, ["synthetic status"], true);
        Assert.Contains("<title>PandaAuth 账户中心 | Panda Labs</title>", html);
        Assert.Contains(heading, html);
    }

    [Fact]
    public void PublicStatusPageKeepsLinksOnPublicAccountCenter()
    {
        var html = MeAuthPage.Render("登录未完成", ["请重试。"], false, "/me/security", pathBase: "/public");
        Assert.Contains("src=\"/public/me/pandaauth-logo-horizontal.png\"", html);
        Assert.Contains("href=\"/public/me/sign-in?returnUrl=%2Fpublic%2Fme%2Fsecurity\"", html);
    }
}
