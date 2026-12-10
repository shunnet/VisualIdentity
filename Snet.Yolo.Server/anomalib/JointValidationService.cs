namespace Snet.Yolo.Server.anomalib;

using SkiaSharp;
using Snet.Yolo.Server.handler;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.models.@enum;
using System.Diagnostics;

/// <summary>在 Server 内完成模型查询、YOLO 识别、Anomalib 定位及空间关联。</summary>
public sealed class JointValidationService(
    AnomalibModelRegistry anomalibModels,
    AnomalibOnnxInference anomalibInference,
    ManageOperate yoloModels,
    YoloValidationService yoloValidation)
{
    /// <summary>仅返回指定用户已注册且可识别的模型。</summary>
    public async Task<JointValidationModels> ListModelsAsync(string owner, CancellationToken cancellationToken = default)
    {
        var anomalib = await anomalibModels.ListAsync(owner, cancellationToken);
        var yolo = (await yoloModels.ListAvailableByOwnerAsync(owner, cancellationToken))
            .Where(model => model.onnxType is OnnxType.ObjectDetection or OnnxType.Segmentation).ToArray();
        return new JointValidationModels(anomalib, yolo);
    }

    /// <summary>校验模型归属，联合模式按 YOLO、Anomalib 顺序借用同一份解码像素。</summary>
    /// <param name="owner">当前用户，用于限定可选模型。</param>
    /// <param name="projectId">Anomalib 模型的工程标识。</param>
    /// <param name="runId">Anomalib 训练记录标识。</param>
    /// <param name="yoloModelIndex">YOLO 验证模型登记编号。</param>
    /// <param name="imagePath">调用方已验证可读取的原图路径。</param>
    /// <param name="mode">联合识别或只运行指定模型。</param>
    /// <param name="onStage">本次识别的阶段通知回调。</param>
    /// <param name="cancellationToken">取消排队、识别或后处理。</param>
    /// <param name="anomalibOptions">异常判定阈值和区域参数。</param>
    /// <param name="yoloParametersJson">YOLO 阈值参数。</param>
    /// <returns>模型各自的结果和空间关联结果。</returns>
    public async Task<JointValidationOutput> IdentifyAsync(
        string owner,
        string? projectId,
        string? runId,
        int? yoloModelIndex,
        string imagePath,
        JointValidationMode mode,
        Action<JointValidationStage>? onStage = null,
        CancellationToken cancellationToken = default,
        AnomalibInferenceOptions? anomalibOptions = null,
        string? yoloParametersJson = null)
    {
        var available = await ListModelsAsync(owner, cancellationToken);
        RegisteredAnomalibModel? anomalibModel = null;
        if (mode != JointValidationMode.YoloOnly)
        {
            anomalibModel = available.Anomalib.FirstOrDefault(model => model.ProjectId == projectId && model.RunId == runId)
                ?? throw new InvalidOperationException("异常检测模型不存在或无权访问。");
        }

        OnnxData? yoloModel = null;
        if (mode != JointValidationMode.AnomalibOnly)
        {
            yoloModel = available.Yolo.FirstOrDefault(model => model.index == yoloModelIndex)
                ?? throw new InvalidOperationException("请选择当前用户的目标检测或实例分割 YOLO 模型。");
        }

        var detections = new List<JointDetection>();
        var yoloMilliseconds = 0L;
        if (yoloModel is not null) { onStage?.Invoke(JointValidationStage.YoloStarted); }
        var yoloTimer = Stopwatch.StartNew();
        using var bitmap = yoloModel is null ? null
            : await Task.Run(() => ImageDecoder.Decode(imagePath), cancellationToken);
        if (yoloModel is not null)
        {
            bitmap!.SetImmutable();
            await IdentifyYoloAsync(yoloModel, bitmap, yoloParametersJson, detections, cancellationToken);
            yoloMilliseconds = yoloTimer.ElapsedMilliseconds;
            onStage?.Invoke(JointValidationStage.YoloCompleted);
        }

        // 联合模式即使 YOLO 没有任何检测框，也要执行 Anomalib。
        cancellationToken.ThrowIfCancellationRequested();
        AnomalibInferenceOutput? anomalib = null;
        if (anomalibModel is not null)
        {
            onStage?.Invoke(JointValidationStage.AnomalibStarted);
            anomalib = bitmap is null
                ? await anomalibInference.IdentifyAsync(anomalibModel.OnnxPath, anomalibModel.ManifestPath, imagePath, cancellationToken, options: anomalibOptions)
                : await anomalibInference.IdentifyDecodedAsync(anomalibModel.OnnxPath, anomalibModel.ManifestPath, bitmap, cancellationToken, includeHeatmap: true, anomalibOptions);
            onStage?.Invoke(JointValidationStage.AnomalibCompleted);
        }

        return new JointValidationOutput(anomalib, JointValidationMatcher.Match(anomalib?.Result.Regions ?? [], detections), mode, yoloModel is not null, yoloMilliseconds);
    }

    /// <summary>借用已按 EXIF 摆正方向的像素完成 YOLO 阶段，并裁剪出有效原图框。</summary>
    /// <param name="yoloModel">当前用户的模型登记。</param>
    /// <param name="bitmap">与 Anomalib 共用的不可变位图，所有权由调用者持有。</param>
    /// <param name="parameters">本次验证的阈值参数。</param>
    /// <param name="detections">接收本次识别的有效检测框。</param>
    /// <param name="cancellationToken">取消排队或识别。</param>
    private async Task IdentifyYoloAsync(OnnxData yoloModel, SKBitmap bitmap, string? parameters,
        List<JointDetection> detections, CancellationToken cancellationToken)
    {
        using var image = SKImage.FromBitmap(bitmap);
        var result = await yoloValidation.IdentifyDecodedAsync(yoloModel, image, parameters, cancellationToken).ConfigureAwait(false);
        if (!result.Status) { throw new InvalidOperationException("YOLO 识别失败：" + result.Message); }
        var imageWidth = bitmap.Width;
        var imageHeight = bitmap.Height;
        if (yoloModel.onnxType == OnnxType.ObjectDetection && result.GetDetails(out List<ObjectDetectionResultData>? boxes) && boxes is not null)
        {
            foreach (var item in boxes)
            {
                var detection = CreateDetection(item.Label.Name, item.Confidence, item.BoundingBox, imageWidth, imageHeight);
                if (detection is not null) { detections.Add(detection); }
            }
        }
        else if (yoloModel.onnxType == OnnxType.Segmentation && result.GetDetails(out List<SegmentationResultData>? segments) && segments is not null)
        {
            foreach (var item in segments)
            {
                var detection = CreateDetection(item.Label.Name, item.Confidence, item.BoundingBox, imageWidth, imageHeight);
                if (detection is not null) { detections.Add(detection); }
            }
        }

    }

    /// <summary>将边界裁剪到摆正后的原图，过滤空框。</summary>
    /// <param name="name">YOLO 类别名。</param>
    /// <param name="confidence">检测置信度。</param>
    /// <param name="bounds">模型映射回输入图的原始边界框。</param>
    /// <param name="imageWidth">摆正后的原图宽度。</param>
    /// <param name="imageHeight">摆正后的原图高度。</param>
    /// <returns>有效检测框，或在无交叠时返回 null。</returns>
    private static JointDetection? CreateDetection(string name, double confidence, SKRectI bounds, int imageWidth, int imageHeight)
    {
        var left = Math.Clamp(bounds.Left, 0, imageWidth);
        var top = Math.Clamp(bounds.Top, 0, imageHeight);
        var right = Math.Clamp(bounds.Right, 0, imageWidth);
        var bottom = Math.Clamp(bounds.Bottom, 0, imageHeight);
        return right > left && bottom > top
            ? new JointDetection(name, confidence, new PixelRectangle(left, top, right - left, bottom - top))
            : null;
    }
}
