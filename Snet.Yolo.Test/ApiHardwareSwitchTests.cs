using Snet.Yolo.Api.Services;
using Snet.Yolo.Server;
using Snet.Yolo.Server.inference;
using Snet.Yolo.Server.models.data;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>硬件切换应退役旧缓存，并允许正在运行的请求安全结束。</summary>
public sealed class ApiHardwareSwitchTests
{
    /// <summary>统一入口传入与模型不匹配的数据，应在访问图片和加载会话前直接失败。</summary>
    [Fact]
    public async Task Identity_DispatchRejectsMismatchedInput()
    {
        await using var operation = new IdentityOperate(new IdentityData());
        var result = await operation.RunAsync(new ClassificationData());
        Assert.False(result.Status);
        Assert.Contains("识别类型错误", result.Message);
    }

    /// <summary>清空缓存不能关闭服务或提前释放活动租约，后续请求须使用新会话。</summary>
    [Fact]
    public async Task Switch_RetiresSessionsWithoutInterruptingActiveRequests()
    {
        using var cache = new InferenceSessionCache();
        using var first = cache.Acquire("Runtime:1:cpu", () => new IdentityOperate());
        var previous = first.Operate;
        cache.InvalidateAll();
        using var second = cache.Acquire("Runtime:1:cpu", () => new IdentityOperate());
        Assert.NotSame(previous, second.Operate);
        await previous.RunAsync(new ObjectDetectionData(), TestContext.Current.CancellationToken);
        first.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => previous.RunAsync(new ObjectDetectionData(), TestContext.Current.CancellationToken));
    }

    /// <summary>切换设备或修改模型前已读取配置的请求，延迟加载时不能重新填充缓存。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldGeneration_UsesTransientSessionAndReleasesIt(bool modelChanged)
    {
        using var cache = new InferenceSessionCache();
        var oldGeneration = cache.Generation;
        if (modelChanged) { cache.Invalidate("Runtime", 1); }
        else { cache.InvalidateAll(); }
        using var old = cache.Acquire("Runtime:1:cpu", () => new IdentityOperate(), oldGeneration);
        using var current = cache.Acquire("Runtime:1:cpu", () => new IdentityOperate(), cache.Generation);
        using var reused = cache.Acquire("Runtime:1:cpu", () => throw new InvalidOperationException(), cache.Generation);
        Assert.NotSame(old.Operate, current.Operate);
        Assert.Same(current.Operate, reused.Operate);
        var transient = old.Operate;
        old.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => transient.RunAsync(new ObjectDetectionData(), TestContext.Current.CancellationToken));
    }

    /// <summary>仅修改硬件时，响应、内存和落盘的空闲超时应当保持原值。</summary>
    [Fact]
    public void HardwareUpdate_PreservesIdleTimeout()
    {
        var path = Path.Combine(Path.GetTempPath(), $"snet-api-runtime-{Guid.NewGuid():N}.json");
        try
        {
            var store = new OnnxRuntimeSettingsStore(path, new() { IdleTimeoutSeconds = 125 });
            using var cache = new InferenceSessionCache();
            var runtime = new OnnxRuntimeService(store, cache);
            Assert.Equal(125, runtime.Configure(new(), TestContext.Current.CancellationToken).IdleTimeoutSeconds);
            Assert.Equal(125, runtime.Current.IdleTimeoutSeconds);
            Assert.Equal(125, new OnnxRuntimeSettingsStore(path).Current.IdleTimeoutSeconds);
        }
        finally { File.Delete(path); }
    }

    /// <summary>单个模型空闲到期时，其它模型和多份活动租约不能被一起回收。</summary>
    [Fact]
    public async Task IdleTimeout_BeginsOnlyWhenLastLeaseReturns()
    {
        var clock = new ManualClock();
        using var cache = new InferenceSessionCache(clock, 60);
        using var first = cache.Acquire("a", () => new IdentityOperate());
        using var second = cache.Acquire("a", () => throw new InvalidOperationException());
        using var other = cache.Acquire("b", () => new IdentityOperate());
        first.Dispose();
        other.Dispose();
        clock.Advance(TimeSpan.FromSeconds(60));
        using var replacement = cache.Acquire("b", () => new IdentityOperate());
        Assert.NotSame(other.Operate, replacement.Operate);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => other.Operate.RunAsync(new ObjectDetectionData(), TestContext.Current.CancellationToken));
        second.Dispose();
        clock.Advance(TimeSpan.FromSeconds(59));
        using var warm = cache.Acquire("a", () => throw new InvalidOperationException());
        Assert.Same(first.Operate, warm.Operate);
    }

    /// <summary>没有后续请求的模型也应由真实定时回调回收。</summary>
    [Fact]
    public async Task IdleTimeout_ReleasesEvenWithNoMoreRequests()
    {
        using var cache = new InferenceSessionCache(TimeProvider.System, 1);
        var operation = new ApiSessionProbe();
        using var lease = cache.Acquire("a", () => operation);
        lease.Dispose();
        await operation.Released.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => operation.RunAsync(new ObjectDetectionData(), TestContext.Current.CancellationToken));
    }
}
