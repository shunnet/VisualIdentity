using Snet.Model.data;
using Snet.Yolo.Server.handler;
using Snet.Yolo.Server.inference;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.models.@enum;
using Snet.Yolo.Server.yolo.Models.Interfaces;

namespace Snet.Yolo.Server;

/// <summary>单图与联合验证共享一个会话，避免并发创建多份模型占用显存。</summary>
internal sealed class YoloValidationSessionCache : IDisposable, IAsyncDisposable
{
    /// <summary>串行保护会话使用、替换和回收；定时回调只尝试进入。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>提供单调时间戳和同一时基的定时器。</summary>
    private readonly TimeProvider _clock;
    /// <summary>一次性空闲回调，由缓存负责释放。</summary>
    private readonly ITimer _timer;
    /// <summary>每次进入会话时读取全站设备快照。</summary>
    private readonly OnnxRuntimeSettingsStore _settings;
    /// <summary>使用已捕获的设备配置创建提供程序。</summary>
    private readonly Func<string, OnnxRuntimeSettings, IExecutionProvider> _create;
    /// <summary>缓存持有的唯一识别会话；持有门锁时才可访问。</summary>
    private IdentityOperate? _session;
    /// <summary>当前会话的模型、所有者与设备标识。</summary>
    private SessionKey _key;
    /// <summary>最近一次识别完成时的单调时间戳。</summary>
    private long _idleSince;
    /// <summary>缓存是否已经关闭，由门锁保护。</summary>
    private bool _disposed;

    /// <summary>创建空缓存；首次识别时才加载模型。</summary>
    /// <param name="settings">宿主设备设置。</param>
    /// <param name="create">提供程序工厂，创建的实例由会话持有。</param>
    /// <param name="clock">空闲计时与定时回调的时间源。</param>
    internal YoloValidationSessionCache(OnnxRuntimeSettingsStore settings, Func<string, OnnxRuntimeSettings, IExecutionProvider> create, TimeProvider clock)
    {
        _settings = settings;
        _create = create;
        _clock = clock;
        _timer = clock.CreateTimer(_ => ExpireIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _settings.IdleTimeoutChanged += RefreshIdleTimeout;
    }

    /// <summary>仅当归属、模型登记、文件版本和执行设备一致时复用会话。</summary>
    /// <param name="Owner">模型所有者。</param>
    /// <param name="Index">登记编号。</param>
    /// <param name="Type">任务类型。</param>
    /// <param name="Path">模型绝对路径。</param>
    /// <param name="Length">模型文件字节数。</param>
    /// <param name="ModifiedUtc">模型文件最近写入时间。</param>
    /// <param name="Device">设备快照的缓存标识。</param>
    private readonly record struct SessionKey(string Owner, int Index, OnnxType Type, string Path, long Length, DateTime ModifiedUtc, string Device);

    /// <summary>在同一会话上串行识别。切换模型或设备时先释放旧会话，失败的会话也会被回收。</summary>
    /// <param name="model">调用方已按所有者校验的模型记录。</param>
    /// <param name="run">借用会话完成本次识别的操作，任务结束后不得保留会话。</param>
    /// <param name="token">取消排队的令牌；取消等待不会影响正在运行的请求。</param>
    /// <returns>本次识别的状态和数据。</returns>
    internal async Task<OperateResult> RunAsync(OnnxData model, Func<IdentityOperate, Task<OperateResult>> run, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var file = new FileInfo(Path.Combine(model.path ?? "", model.name ?? ""));
            var snapshot = _settings.Current;
            var type = model.onnxType ?? OnnxType.ObjectDetection;
            var key = new SessionKey(model.owner, model.index, type, file.FullName, file.Length, file.LastWriteTimeUtc, snapshot.CacheKey);
            if (_session is null || _key != key || _clock.GetElapsedTime(_idleSince) >= TimeSpan.FromSeconds(snapshot.IdleTimeoutSeconds))
            {
                await ReleaseSessionAsync().ConfigureAwait(false);
                _session = new IdentityOperate(new IdentityData
                {
                    SN = PublicHandler.DefaultSN + "-validation",
                    Hardware = _create(file.FullName, snapshot),
                    IdentifyType = type,
                });
                _key = key;
            }
            var result = await run(_session).ConfigureAwait(false);
            if (result.Status)
            {
                _idleSince = _clock.GetTimestamp();
                _timer.Change(TimeSpan.FromSeconds(_settings.Current.IdleTimeoutSeconds), Timeout.InfiniteTimeSpan);
            }
            else { await ReleaseSessionAsync().ConfigureAwait(false); }
            return result;
        }
        catch { await ReleaseSessionAsync().ConfigureAwait(false); throw; }
        finally { _gate.Release(); }
    }

    /// <summary>在回调中复核空闲时长，只回收已到期且没有在用的会话。</summary>
    internal void ExpireIdle()
    {
        // 若正在识别，调用方会在结束时重新计时；晚到的回调必须再次核对空闲时长。
        if (!_gate.Wait(0)) { return; }
        try { RefreshIdleTimer(); }
        finally { _gate.Release(); }
    }

    /// <summary>保存设置后按原有空闲起点重新计时，避免打断正在执行的识别。</summary>
    private void RefreshIdleTimeout()
    {
        _gate.Wait();
        try { RefreshIdleTimer(); }
        finally { _gate.Release(); }
    }

    /// <summary>持有门锁时检查到期时间，尚未到期则重新安排回调。</summary>
    private void RefreshIdleTimer()
    {
        if (_session is null) { return; }
        var remaining = TimeSpan.FromSeconds(_settings.Current.IdleTimeoutSeconds) - _clock.GetElapsedTime(_idleSince);
        if (remaining <= TimeSpan.Zero) { DetachSession()?.Dispose(); }
        else { _timer.Change(remaining, Timeout.InfiniteTimeSpan); }
    }

    /// <summary>在门锁内摘除会话，向调用者移交唯一的释放责任。</summary>
    /// <returns>原会话；缓存为空时返回 null。</returns>
    private IdentityOperate? DetachSession()
    {
        var session = _session;
        _session = null;
        return session;
    }

    /// <summary>在异步识别流程内摘除旧会话，等待它完成释放后才允许分配下一份模型。</summary>
    private ValueTask ReleaseSessionAsync() => DetachSession()?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>同步宿主关闭时等待当前识别结束，再释放定时器和会话。</summary>
    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed) { return; }
            _disposed = true;
            _settings.IdleTimeoutChanged -= RefreshIdleTimeout;
            _timer.Dispose();
            DetachSession()?.Dispose();
        }
        finally { _gate.Release(); }
    }

    /// <summary>异步等待活动请求及定时回调结束，并释放缓存持有的原生资源。</summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) { return; }
            _disposed = true;
            _settings.IdleTimeoutChanged -= RefreshIdleTimeout;
            await _timer.DisposeAsync().ConfigureAwait(false);
            await ReleaseSessionAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
