using Microsoft.AspNetCore.Components.Authorization;
using System.Security.Claims;

namespace Snet.Yolo.Test;

/// <summary>隔离模拟身份切换，可让首次读取延迟到下一次登录之后再完成。</summary>
internal sealed class ChangingAuthenticationProvider : AuthenticationStateProvider
{
    private readonly TaskCompletionSource<AuthenticationState> _initial = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<AuthenticationState>? _updated;

    /// <summary>首次等待测试放行，后续返回切换后的身份。</summary>
    public override Task<AuthenticationState> GetAuthenticationStateAsync() => _updated ?? _initial.Task;

    /// <summary>模拟旧用户的认证请求终于完成。</summary>
    public void CompleteInitial() => _initial.SetResult(CreateState("previous"));

    /// <summary>发布新的业务用户，空值表示注销。</summary>
    public void SwitchTo(string? name)
    {
        _updated = Task.FromResult(CreateState(name));
        NotifyAuthenticationStateChanged(_updated);
    }

    private static AuthenticationState CreateState(string? name)
        => new(new ClaimsPrincipal(name is null
            ? new ClaimsIdentity()
            : new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "test")));
}
