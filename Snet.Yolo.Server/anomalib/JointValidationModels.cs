namespace Snet.Yolo.Server.anomalib;

using Snet.Yolo.Server.models.data;

/// <summary>当前用户可用于联合验证的模型。</summary>
public sealed record JointValidationModels(IReadOnlyList<RegisteredAnomalibModel> Anomalib, IReadOnlyList<OnnxData> Yolo);
