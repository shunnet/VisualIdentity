namespace Snet.Yolo.Test;

/// <summary>为测试结束后的数据回收提供独立于测试运行器的取消边界。</summary>
internal static class TestCleanup
{
    /// <summary>
    /// 即使测试已取消，也给临时项目和数据库记录保留清理时间，避免后续测试读到残留数据。
    /// 同一个 finally 块共享超时，调用方负责释放令牌源。
    /// </summary>
    internal static CancellationTokenSource CreateTimeout() => new(TimeSpan.FromSeconds(30));
}
