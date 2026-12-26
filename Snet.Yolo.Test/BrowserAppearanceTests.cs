using Microsoft.Extensions.Logging.Abstractions;
using Snet.Yolo.Tasks.Core.Localization;
using Snet.Yolo.Tasks.Services;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>外观控件、设置页与首屏恢复共享同一浏览器模块。</summary>
public sealed class BrowserAppearanceTests
{
    /// <summary>首次断线允许重试，脚本未确认时不能将语言更新到服务端或错误提示成功。</summary>
    [Fact]
    public async Task Reconnect_RestoresOnceAndCommitsOnlyConfirmedChanges()
    {
        var js = new AppearanceJsRuntime { Disconnected = true };
        var language = new LanguageManager();
        var theme = new ThemeManager();
        var toast = new ToastService();
        var settings = new AppearanceSettingsStore(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        await using (var appearance = new BrowserAppearance(js, settings, language, theme, toast, NullLogger<BrowserAppearance>.Instance))
        {
            await appearance.InitializeAsync();
            Assert.Equal(0, js.Imports);
            js.Disconnected = false;
            await appearance.InitializeAsync();
            Assert.Equal("en-US", language.CurrentLanguageCode);
            Assert.Equal("dark", theme.Current);
            await appearance.ToggleThemeAsync();
            Assert.Equal("light", theme.Current);
            js.FailLanguageChange = true;
            await appearance.SetLanguageAsync("zh-CN");
            Assert.Equal("en-US", language.CurrentLanguageCode);
            Assert.Single(toast.Entries);
            Assert.False(await appearance.SaveAsync());
            js.FailLanguageChange = false;
            await appearance.SetLanguageAsync("zh-CN");
            Assert.Equal("zh-CN", language.CurrentLanguageCode);
            Assert.True(await appearance.SaveAsync());
            Assert.Equal(1, js.Imports);
        }
        Assert.Equal(1, js.Releases);
    }
}
