namespace Snet.Yolo.Server.inference;

/// <summary>验证和监测共用的模型空闲回收时间范围，单位为秒。</summary>
public static class InferenceIdleTimeout
{
    /// <summary>默认保留一小时。</summary>
    public const int DefaultSeconds = 3600;
    /// <summary>允许的最短空闲时间。</summary>
    public const int MinimumSeconds = 1;
    /// <summary>允许的最长空闲时间为一天。</summary>
    public const int MaximumSeconds = 86400;

    /// <summary>检查空闲时间是否在允许范围内。</summary>
    /// <param name="seconds">最后一次识别完成后的空闲秒数。</param>
    public static bool IsValid(int seconds) => seconds is >= MinimumSeconds and <= MaximumSeconds;

    /// <summary>拒绝超出支持范围的配置。</summary>
    /// <param name="seconds">要保存的空闲秒数。</param>
    public static void Validate(int seconds)
    {
        if (!IsValid(seconds))
        {
            throw new ArgumentOutOfRangeException(nameof(seconds), $"模型空闲回收时间必须在 {MinimumSeconds} 至 {MaximumSeconds} 秒之间。");
        }
    }
}
