using System.Text.Json.Serialization;

namespace Snet.Yolo.Server.inference;

/// <summary>不可变的宿主推理硬件配置，保证一次会话创建使用一致的设备。</summary>
public sealed record OnnxRuntimeSettings
{
    /// <summary>执行硬件；宿主可指定自己的部署默认值。</summary>
    public OnnxRuntimeHardware Hardware { get; init; } = OnnxRuntimeHardware.Cpu;
    /// <summary>CUDA 设备编号；CPU 模式下保留选择但不启用 GPU。</summary>
    public int GpuId { get; init; }
    /// <summary>站点验证会话从最后一次识别完成到回收的秒数。</summary>
    public int IdleTimeoutSeconds { get; init; } = InferenceIdleTimeout.DefaultSeconds;
    /// <summary>会话缓存标识；CPU 模式忽略未启用的 GPU 编号。</summary>
    [JsonIgnore]
    public string CacheKey => Hardware == OnnxRuntimeHardware.Cpu ? "cpu" : $"cuda:{GpuId}";

    /// <summary>校验设备与空闲时间。</summary>
    public void Validate()
    {
        if (!Enum.IsDefined(Hardware) || GpuId < 0) { throw new ArgumentException("ONNX Runtime 硬件配置无效。"); }
        InferenceIdleTimeout.Validate(IdleTimeoutSeconds);
    }
}
