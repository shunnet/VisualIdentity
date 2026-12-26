using Snet.Yolo.Tasks.Services;
using System.Security.Claims;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>验证电路最新身份与独立传输身份之间的边界。</summary>
public sealed class CurrentUserContextTests
{
    /// <summary>旧请求延迟返回时必须使用新用户，后续注销不能保留原有权限。</summary>
    [Fact]
    public async Task ChangeWhileAuthenticating_UsesNewestIdentityAndRejectsLogout()
    {
        var provider = new ChangingAuthenticationProvider();
        using var users = new CurrentUserContext(provider);
        var pending = users.GetRequiredUserNameAsync();
        Assert.False(pending.IsCompleted);
        provider.SwitchTo("current");
        provider.CompleteInitial();
        Assert.Equal("current", await pending);
        provider.SwitchTo(null);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await users.GetRequiredUserNameAsync());
    }

    /// <summary>后台上传沿用入口快照，不能因原电路切换登录用户而改写所属用户。</summary>
    [Fact]
    public async Task TransferSnapshot_IsIndependentOfSubsequentSignIn()
    {
        var provider = new ChangingAuthenticationProvider();
        using var users = new CurrentUserContext(provider);
        users.SetTransferPrincipal(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "upload-owner")], "test")));
        provider.SwitchTo("another");
        Assert.Equal("upload-owner", await users.GetRequiredUserNameAsync());
    }
}
