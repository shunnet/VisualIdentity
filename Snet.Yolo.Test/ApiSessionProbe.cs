using Snet.Yolo.Server;

namespace Snet.Yolo.Test;

/// <summary>观察由定时器触发的真实会话释放，避免反复使用已归还的租约。</summary>
internal sealed class ApiSessionProbe : IdentityOperate
{
    /// <summary>保持测试继续操作不占用计时器回调线程。</summary>
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>底层会话释放完成后通知等待方。</summary>
    public Task Released => _released.Task;

    /// <inheritdoc/>
    public override void Dispose()
    {
        base.Dispose();
        _released.TrySetResult();
    }
}
