using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace Snet.Yolo.Tasks.Services;

/// <summary>为当前 Blazor 电路提供可信的登录用户标识。</summary>
public sealed class CurrentUserContext : IDisposable
{
    private readonly AuthenticationStateProvider _authenticationStateProvider;
    private Task<AuthenticationState>? _updatedState;
    private ClaimsPrincipal? _transferPrincipal;

    /// <summary>延迟首次读取身份，后台传输作用域可在没有 Blazor 电路的情况下直接使用入口快照。</summary>
    public CurrentUserContext(AuthenticationStateProvider authenticationStateProvider)
    {
        _authenticationStateProvider = authenticationStateProvider;
        _authenticationStateProvider.AuthenticationStateChanged += OnAuthenticationStateChanged;
    }

    /// <summary>保存最新的认证任务，切换用户时不再使用仍在等待中的旧身份。</summary>
    private void OnAuthenticationStateChanged(Task<AuthenticationState> state)
        => Volatile.Write(ref _updatedState, state);

    /// <summary>电路或独立传输作用域结束时解除身份订阅。</summary>
    public void Dispose()
        => _authenticationStateProvider.AuthenticationStateChanged -= OnAuthenticationStateChanged;

    /// <summary>后台传输作用域使用入口已经验证的身份快照，不依赖已销毁的 Blazor 电路。</summary>
    internal void SetTransferPrincipal(ClaimsPrincipal principal)
        => _transferPrincipal = new ClaimsPrincipal(principal);

    /// <summary>获取可用于创建独立传输任务的可信身份。</summary>
    internal async Task<ClaimsPrincipal> GetPrincipalAsync()
    {
        if (_transferPrincipal is not null) { return _transferPrincipal; }

        Task<AuthenticationState>? snapshot;
        AuthenticationState state;
        do
        {
            snapshot = Volatile.Read(ref _updatedState);
            state = await (snapshot ?? _authenticationStateProvider.GetAuthenticationStateAsync());
        }
        while (!ReferenceEquals(snapshot, Volatile.Read(ref _updatedState)));
        return state.User;
    }

    /// <summary>检查可信登录状态中的管理员角色；用于修改宿主全局配置。</summary>
    public async ValueTask<bool> IsAdministratorAsync()
    {
        var principal = await GetPrincipalAsync();
        return principal.Identity?.IsAuthenticated == true && principal.IsInRole("Admin");
    }

    /// <summary>获取当前登录用户名；未登录时拒绝继续访问用户数据。</summary>
    public async ValueTask<string> GetRequiredUserNameAsync()
    {
        var principal = await GetPrincipalAsync();
        var userName = principal.Identity?.Name;
        if (principal.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("当前登录状态无效，请重新登录。");
        }
        return userName;
    }
}
