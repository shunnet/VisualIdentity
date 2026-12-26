using Microsoft.JSInterop;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>可模拟首屏断线和脚本失败的外观模块，验证同一电路内模块的加载和释放次数。</summary>
internal sealed class AppearanceJsRuntime : IJSRuntime, IJSObjectReference
{
    public int Imports { get; private set; }
    public int Releases { get; private set; }
    public bool Disconnected { get; set; }
    public bool FailLanguageChange { get; set; }

    /// <summary>模拟异步脚本调用失败，使外观服务也实际走到等待任务的异常处理路径。</summary>
    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
    {
        try { return InvokeAsync<TValue>(identifier, TestContext.Current.CancellationToken, args); }
        catch (Exception error) when (error is JSException or JSDisconnectedException)
        {
            return ValueTask.FromException<TValue>(error);
        }
    }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<TValue>(cancellationToken); }
        if (Disconnected) { throw new JSDisconnectedException("Test disconnect"); }
        if (identifier == "import") { Imports++; }
        object? result = identifier switch
        {
            "import" => this,
            "initializePreferences" => "en-US",
            "getTheme" => "dark",
            "toggleTheme" => "light",
            "setLanguage" when FailLanguageChange => throw new JSException("Test failure"),
            "setLanguage" or "setTheme" => null,
            _ => throw new InvalidOperationException(identifier)
        };
        return ValueTask.FromResult(result is null ? default! : (TValue)result);
    }

    public ValueTask DisposeAsync()
    {
        Releases++;
        return ValueTask.CompletedTask;
    }
}
