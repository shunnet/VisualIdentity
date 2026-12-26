using Microsoft.JSInterop;
using Snet.Yolo.Tasks.Core.Localization;

namespace Snet.Yolo.Tasks.Services;

/// <summary>每个 Blazor 电路共享一份浏览器外观模块。串行化首屏恢复、快捷切换和保存，避免异步返回覆盖较新的选择。</summary>
public sealed class BrowserAppearance(
    IJSRuntime js,
    AppearanceSettingsStore settings,
    LanguageManager language,
    ThemeManager theme,
    ToastService toast,
    ILogger<BrowserAppearance> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IJSObjectReference? _module;
    private bool _initialized;
    private bool _disposed;

    /// <summary>首屏按本机偏好恢复语言和主题，不存在时取站点默认值。</summary>
    public Task InitializeAsync() => ApplyAsync();

    /// <summary>按浏览器当前主题切换，快速连续点击仍按请求顺序生效。</summary>
    public Task ToggleThemeAsync() => ApplyAsync(toggleTheme: true);

    /// <summary>将指定的主题同步到浏览器和当前电路。</summary>
    public Task SetThemeAsync(string value) => ApplyAsync(selectedTheme: value);

    /// <summary>将指定的语言同步到浏览器和当前电路。</summary>
    public Task SetLanguageAsync(string value) => ApplyAsync(selectedLanguage: value);

    /// <summary>保存当前两项偏好。浏览器未确认时调用方不显示保存成功。</summary>
    public Task<bool> SaveAsync() => ApplyAsync(saveCurrent: true);

    private async Task<bool> ApplyAsync(string? selectedTheme = null, string? selectedLanguage = null,
        bool toggleTheme = false, bool saveCurrent = false)
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) { return false; }
            var module = _module ??= await js.InvokeAsync<IJSObjectReference>("import", WebAssetVersion.Versioned("./js/app-shell.js"));
            if (!_initialized)
            {
                var defaults = settings.Current;
                var culture = await module.InvokeAsync<string>("initializePreferences", defaults.Language, defaults.Theme);
                var initialTheme = await module.InvokeAsync<string>("getTheme");
                language.SetLanguage(culture);
                theme.SetTheme(initialTheme);
                _initialized = true;
            }
            if (saveCurrent)
            {
                selectedTheme = theme.Current;
                selectedLanguage = language.CurrentLanguageCode;
            }
            if (toggleTheme)
            {
                theme.SetTheme(await module.InvokeAsync<string>("toggleTheme"));
            }
            if (selectedTheme is not null)
            {
                await module.InvokeVoidAsync("setTheme", selectedTheme);
                theme.SetTheme(selectedTheme);
            }
            if (selectedLanguage is not null)
            {
                await module.InvokeVoidAsync("setLanguage", selectedLanguage);
                if (selectedLanguage != language.CurrentLanguageCode) { language.SetLanguage(selectedLanguage); }
            }
            return true;
        }
        catch (JSDisconnectedException) { return false; }
        catch (Exception error) when (error is JSException or OperationCanceledException)
        {
            logger.LogWarning(error, "无法与当前浏览器同步外观，下一次操作时重试");
            if (selectedTheme is not null || selectedLanguage is not null || toggleTheme || saveCurrent)
            {
                toast.ShowError(language.Translate("SaveFailed"));
            }
            return false;
        }
        finally { _gate.Release(); }
    }

    /// <summary>等待正在进行的操作结束，避免切换页面时提前释放其他组件仍在使用的模块。</summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) { return; }
            _disposed = true;
            if (_module is not null) { await _module.DisposeAsync(); }
        }
        catch (JSDisconnectedException) { }
        catch (Exception error) when (error is JSException or OperationCanceledException)
        {
            logger.LogDebug(error, "释放浏览器外观模块时连接已不可用");
        }
        finally { _gate.Release(); }
    }
}
