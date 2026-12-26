using Snet.Yolo.Server;
using Snet.Yolo.Server.inference;

namespace Snet.Yolo.Api.Services;

/// <summary>
/// 在请求之间复用已初始化的识别会话。每个缓存的识别操作会在内部串行访问，
/// 避免每张图片都重新创建原生 ONNX 资源。
/// </summary>
public sealed class InferenceSessionCache : IDisposable, IAsyncDisposable
{
    private readonly Dictionary<string, InferenceSessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly object _sessionLock = new();
    private bool _disposed;
    private long _generation;
    /// <summary>通过单调时间戳核对回调，避免系统时间调整干扰回收。</summary>
    private readonly TimeProvider _clock;
    /// <summary>独立 API 进程启动时读取的 YOLO 会话空闲期限。</summary>
    private readonly TimeSpan _idleTimeout;

    /// <summary>使用与验证页相同的默认会话空闲期限。</summary>
    public InferenceSessionCache() : this(TimeProvider.System, InferenceIdleTimeout.DefaultSeconds) { }

    /// <summary>建立按模型、设备和配置独立计时的会话缓存。活动租约不计入空闲时间。</summary>
    /// <param name="clock">定时器及单调时钟。</param>
    /// <param name="idleTimeoutSeconds">最后一份租约归还后的空闲秒数。</param>
    public InferenceSessionCache(TimeProvider clock, int idleTimeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(clock);
        InferenceIdleTimeout.Validate(idleTimeoutSeconds);
        _clock = clock;
        _idleTimeout = TimeSpan.FromSeconds(idleTimeoutSeconds);
    }

    /// <summary>会话缓存代次，模型更新、删除或切换设备时递增。</summary>
    public long Generation { get { lock (_sessionLock) { return _generation; } } }

    /// <summary>获取已有会话，或以原子方式创建一次。</summary>
    /// <param name="key">包含执行提供程序、模型标识和执行设置的稳定缓存键。</param>
    /// <param name="factory">仅由成功创建会话的调用方执行的工厂方法。</param>
    /// <param name="generation">可选缓存代次；旧请求仅创建临时会话。</param>
    /// <returns>可复用的识别操作。</returns>
    public InferenceSessionLease Acquire(string key, Func<IdentityOperate> factory, long? generation = null)
    {
        InferenceSessionEntry entry;
        IdentityOperate? expired = null;
        lock (_sessionLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (generation is not null && generation != _generation)
            {
                entry = new InferenceSessionEntry(key, new Lazy<IdentityOperate>(factory, LazyThreadSafetyMode.ExecutionAndPublication)) { Retired = true };
            }
            else if (!_sessions.TryGetValue(key, out entry!)
                || (entry.Users == 0 && _clock.GetElapsedTime(entry.IdleSince) >= _idleTimeout))
            {
                // 定时回调可能延迟。到期后先移除旧实例，再在锁外释放并加载新实例。
                if (entry is not null) { expired = Retire(entry); }
                entry = new InferenceSessionEntry(key, new Lazy<IdentityOperate>(factory, LazyThreadSafetyMode.ExecutionAndPublication));
                _sessions[key] = entry;
            }
            entry.Users++;
        }
        if (expired is not null) { try { expired.Dispose(); } catch { } }
        try { return new InferenceSessionLease(this, entry, entry.Value.Value); }
        catch
        {
            Release(entry, failed: true);
            throw;
        }
    }

    /// <summary>模型元数据或文件变更后，移除并释放对应会话。</summary>
    /// <param name="providerTag">执行提供程序标识。</param>
    /// <param name="modelIndex">数据库中的模型下标。</param>
    public void Invalidate(string providerTag, int modelIndex)
    {
        var prefix = providerTag + ":" + modelIndex + ":";
        List<IdentityOperate> removed = [];
        lock (_sessionLock)
        {
            // 即使此刻还未缓存该模型，也要让已读取旧登记的在途请求只能使用临时会话。
            _generation++;
            foreach (var key in _sessions.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                var entry = _sessions[key];
                _sessions.Remove(key);
                if (Retire(entry) is { } session) { removed.Add(session); }
            }
        }
        foreach (var session in removed) { try { session.Dispose(); } catch { } }
    }

    /// <summary>硬件切换时退役全部会话；活动租约结束后释放，不关闭缓存服务。</summary>
    public void InvalidateAll()
    {
        foreach (var session in RetireAll(dispose: false)) { try { session.Dispose(); } catch { } }
    }

    /// <summary>关闭缓存并延迟释放仍在使用的会话。</summary>
    public void Dispose()
    {
        foreach (var session in RetireAll()) { try { session.Dispose(); } catch { } }
    }

    /// <summary>异步关闭缓存并释放无活动请求的会话。</summary>
    /// <returns>异步释放任务。</returns>
    public async ValueTask DisposeAsync()
    {
        foreach (var session in RetireAll()) { try { await session.DisposeAsync(); } catch { } }
    }

    /// <summary>归还活动租约，最后一个请求释放已退役会话。</summary>
    /// <param name="entry">被租用的条目。</param>
    /// <param name="failed">会话创建或执行是否失败。</param>
    internal void Release(InferenceSessionEntry entry, bool failed = false)
    {
        IdentityOperate? session;
        lock (_sessionLock)
        {
            if (failed && _sessions.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
            {
                _sessions.Remove(entry.Key);
                entry.Retired = true;
            }
            entry.Users--;
            session = entry.Retired ? Retire(entry) : null;
            if (!entry.Retired && entry.Users == 0)
            {
                entry.IdleSince = _clock.GetTimestamp();
                entry.Timer ??= _clock.CreateTimer(_ => Expire(entry), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                entry.Timer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
            }
        }
        if (session is not null) { try { session.Dispose(); } catch { } }
    }

    /// <summary>迟到的回调只能处理原实例。若又有请求归还过租约，按新的截止时间续排。</summary>
    /// <param name="entry">最初安排这次回调的会话条目。</param>
    private void Expire(InferenceSessionEntry entry)
    {
        IdentityOperate? expired;
        lock (_sessionLock)
        {
            if (entry.Retired || entry.Users != 0) { return; }
            var remaining = _idleTimeout - _clock.GetElapsedTime(entry.IdleSince);
            if (remaining > TimeSpan.Zero)
            {
                entry.Timer!.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            _sessions.Remove(entry.Key);
            expired = Retire(entry);
        }
        if (expired is not null) { try { expired.Dispose(); } catch { } }
    }

    /// <summary>原子推进缓存代次，并取得可在锁外释放的会话。</summary>
    /// <param name="dispose">是否永久关闭缓存。</param>
    /// <returns>没有活动租约的会话。</returns>
    private List<IdentityOperate> RetireAll(bool dispose = true)
    {
        List<IdentityOperate> removed = [];
        lock (_sessionLock)
        {
            if (_disposed) { return removed; }
            _disposed = dispose;
            _generation++;
            foreach (var entry in _sessions.Values)
            {
                if (Retire(entry) is { } session) { removed.Add(session); }
            }
            _sessions.Clear();
        }
        return removed;
    }

    /// <summary>取得一个已空闲条目的一次性释放权。</summary>
    /// <param name="entry">待退役的缓存条目。</param>
    /// <returns>可以立即释放的会话；仍被使用时为空。</returns>
    private static IdentityOperate? Retire(InferenceSessionEntry entry)
    {
        entry.Retired = true;
        if (entry.Users != 0 || entry.Disposed) { return null; }
        entry.Disposed = true;
        entry.Timer?.Dispose();
        return entry.Value.IsValueCreated ? entry.Value.Value : null;
    }

}
