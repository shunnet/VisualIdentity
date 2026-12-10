using Snet.Model.data;
using Snet.Yolo.Server;
using Snet.Yolo.Server.inference;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.yolo.Core;
using Snet.Yolo.Server.yolo.Models;
using Snet.Yolo.Server.yolo.Models.Interfaces;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>验证单图识别的会话隔离、空闲释放及排队取消。</summary>
public sealed class YoloValidationSessionTests
{
    /// <summary>模型、所有者、文件版本或设备变化后重建会话；识别失败也应释放旧实例。</summary>
    [Fact]
    public async Task ReusesOnlyMatchingModelFileOwnerAndDevice()
    {
        using var files = new TestFiles();
        var providers = new List<ProbeProvider>();
        await using var cache = new YoloValidationSessionCache(files.Settings, (_, settings) =>
        {
            var provider = new ProbeProvider(settings.CacheKey);
            providers.Add(provider);
            return provider;
        }, new ManualClock());
        var model = files.Model;
        Task<OperateResult> Run() => cache.RunAsync(model, Success, TestContext.Current.CancellationToken);

        await Run();
        await Run();
        Assert.Single(providers);
        model.index++;
        await Run();
        model.owner = "bob";
        await Run();
        File.SetLastWriteTimeUtc(files.Path, DateTime.UtcNow.AddMinutes(-2));
        await Run();
        files.Settings.Save(new() { Hardware = OnnxRuntimeHardware.Cuda, GpuId = 2 });
        await Run();
        Assert.Equal(5, providers.Count);
        Assert.All(providers.Take(4), p => Assert.Equal(1, p.Disposals));
        Assert.Equal("cuda:2", providers[^1].Device);
        await cache.RunAsync(model, _ => Task.FromResult(OperateResult.CreateFailureResult("error")), TestContext.Current.CancellationToken);
        Assert.Equal(1, providers[^1].Disposals);
        await Run();
        Assert.Equal(6, providers.Count);
    }

    /// <summary>模拟长时间占用、排队取消和晚到的定时回调，检查每份会话只释放一次。</summary>
    [Fact]
    public async Task CancellationAndIdleTimerCannotReleaseAnActiveSession()
    {
        using var files = new TestFiles();
        var clock = new ManualClock();
        var providers = new List<ProbeProvider>();
        await using var cache = new YoloValidationSessionCache(files.Settings, (_, _) =>
        {
            var provider = new ProbeProvider("cpu");
            providers.Add(provider);
            return provider;
        }, clock);
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource<OperateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        files.Settings.SaveIdleTimeout(20);
        var active = cache.RunAsync(files.Model, _ => release.Task, token);
        try
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            cache.ExpireIdle();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var waiting = cache.RunAsync(files.Model, Success, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.Equal(0, Assert.Single(providers).Disposals);
        }
        finally { release.TrySetResult(OperateResult.CreateSuccessResult("ok")); }
        await active;
        clock.Advance(TimeSpan.FromSeconds(19));
        await cache.RunAsync(files.Model, Success, token);
        clock.Advance(TimeSpan.FromSeconds(2));
        cache.ExpireIdle();
        Assert.Equal(0, Assert.Single(providers).Disposals);
        clock.Advance(TimeSpan.FromSeconds(18));
        cache.ExpireIdle();
        Assert.Equal(1, providers[0].Disposals);
        await cache.RunAsync(files.Model, Success, token);
        await cache.DisposeAsync();
        Assert.Equal(1, providers[1].Disposals);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => cache.RunAsync(files.Model, Success, token));
    }

    /// <summary>默认两分钟仍复用同一个会话，缩短期限后按原空闲起点回收。</summary>
    [Fact]
    public async Task SavedIdleTimeoutAppliesToExistingSession()
    {
        using var files = new TestFiles();
        var clock = new ManualClock();
        var providers = new List<ProbeProvider>();
        await using var cache = new YoloValidationSessionCache(files.Settings, (_, _) =>
        {
            var provider = new ProbeProvider("cpu");
            providers.Add(provider);
            return provider;
        }, clock);
        var token = TestContext.Current.CancellationToken;
        await cache.RunAsync(files.Model, Success, token);
        clock.Advance(TimeSpan.FromMinutes(2));
        cache.ExpireIdle();
        await cache.RunAsync(files.Model, Success, token);
        Assert.Equal(0, Assert.Single(providers).Disposals);

        clock.Advance(TimeSpan.FromSeconds(10));
        files.Settings.SaveIdleTimeout(5);
        Assert.Equal(1, providers[0].Disposals);
        await cache.RunAsync(files.Model, Success, token);
        clock.Advance(TimeSpan.FromSeconds(5));
        cache.ExpireIdle();
        Assert.Equal(1, providers[1].Disposals);
    }

    /// <summary>返回成功状态，使测试只观察会话生命周期。</summary>
    private static Task<OperateResult> Success(IdentityOperate _) => Task.FromResult(OperateResult.CreateSuccessResult("ok"));

    /// <summary>记录设备和释放次数的测试提供程序；这些测试不会调用推理。</summary>
    private sealed class ProbeProvider(string device) : IExecutionProvider
    {
        /// <summary>创建提供程序时的设备标识。</summary>
        public string Device => device;
        /// <summary>已经收到的释放调用次数。</summary>
        public int Disposals { get; private set; }
        /// <inheritdoc/>
        public OnnxModel OnnxData => throw new NotSupportedException();
        /// <inheritdoc/>
        public object Session => throw new NotSupportedException();
        /// <inheritdoc/>
        public InferenceResult Run<T>(T[] input) where T : unmanaged => throw new NotSupportedException();
        /// <inheritdoc/>
        public void Dispose() => Disposals++;
    }

    /// <summary>隔离各用例使用的模型文件和设备配置。</summary>
    private sealed class TestFiles : IDisposable
    {
        /// <summary>本次测试独有的模型占位文件路径。</summary>
        public string Path { get; } = System.IO.Path.GetTempFileName();
        /// <summary>指向占位文件的可变模型记录，用于模拟登记变化。</summary>
        public OnnxData Model { get; }
        /// <summary>独立的测试设备配置。</summary>
        public OnnxRuntimeSettingsStore Settings { get; }

        /// <summary>创建临时模型记录及其私有设置存储。</summary>
        public TestFiles()
        {
            Model = new() { index = 1, owner = "alice", path = System.IO.Path.GetDirectoryName(Path), name = System.IO.Path.GetFileName(Path) };
            Settings = new(Path + ".json");
        }

        /// <summary>清理当前测试创建的模型文件和设置文件。</summary>
        public void Dispose()
        {
            File.Delete(Path);
            File.Delete(Path + ".json");
        }
    }
}
