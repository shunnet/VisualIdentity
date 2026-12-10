using Snet.Model.data;
using Snet.Yolo.Server.handler;
using Snet.Yolo.Server.inference;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.models.@enum;
using Snet.Yolo.Server.yolo.Models.Interfaces;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Snet.Yolo.Server;

/// <summary>使用 Server 的模型管理与推理内核执行 YOLO 验证。</summary>
/// <param name="models">按用户归属查询模型的管理器。</param>
/// <param name="createProvider">逐次创建会话的工厂，供自行管理硬件配置的宿主使用。</param>
public sealed class YoloValidationService(ManageOperate models, Func<string, IExecutionProvider> createProvider) : IDisposable, IAsyncDisposable
{
    private readonly YoloValidationSessionCache? _sessions;

    /// <summary>按全站设备快照短时复用验证会话。</summary>
    /// <param name="models">共享的模型管理器。</param>
    /// <param name="settings">服务器推理设备设置，每次取得会话时读取。</param>
    /// <param name="createProvider">使用指定设备快照创建提供程序，并将所有权转移给识别操作。</param>
    public YoloValidationService(ManageOperate models, OnnxRuntimeSettingsStore settings, Func<string, OnnxRuntimeSettings, IExecutionProvider> createProvider)
        : this(models, path => createProvider(path, settings.Current))
    {
        _sessions = new(settings, createProvider, TimeProvider.System);
    }

    /// <inheritdoc/>
    public void Dispose() => _sessions?.Dispose();

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _sessions?.DisposeAsync() ?? ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>使用数值阈值识别一张图片。</summary>
    /// <param name="owner">验证模型所有者。</param>
    /// <param name="modelIndex">模型登记编号。</param>
    /// <param name="image">完整的编码图像字节。</param>
    /// <param name="confidence">最低目标置信度。</param>
    /// <param name="iou">重叠框筛选的交并比阈值。</param>
    /// <param name="pixelConfidence">分割任务的像素置信度阈值。</param>
    /// <param name="cancellationToken">取消查询或等待识别的令牌。</param>
    /// <returns>本次调用的状态和识别结果。</returns>
    public Task<OperateResult> IdentifyAsync(string owner, int modelIndex, byte[] image, double confidence = 0.25, double iou = 0.45, double pixelConfidence = 0.65, CancellationToken cancellationToken = default)
        => IdentifyAsync(owner, modelIndex, image, JsonSerializer.Serialize(new { Confidence = confidence, Iou = iou, PixelConfidence = pixelConfidence }), cancellationToken);

    /// <summary>校验模型归属与文件状态，再按模型类型执行识别。</summary>
    /// <param name="owner">当前用户。</param>
    /// <param name="modelIndex">模型登记编号。</param>
    /// <param name="image">本次识别借用的编码图像。</param>
    /// <param name="parametersJson">与模型类型对应的识别参数。</param>
    /// <param name="cancellationToken">取消查询或等待会话的令牌。</param>
    /// <returns>包含识别结果或失败原因的操作结果。</returns>
    public async Task<OperateResult> IdentifyAsync(string owner, int modelIndex, byte[] image, string parametersJson, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var query = await models.QueryAsync(owner, modelIndex, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!query.GetDetails(out List<OnnxData>? matches) || matches is not [var model] ||
            !File.Exists(Path.Combine(model.path ?? "", model.name ?? "")))
        {
            return OperateResult.CreateFailureResult("模型不存在或无权访问。");
        }
        var type = model.onnxType ?? OnnxType.ObjectDetection;
        if (_sessions is not null)
        {
            return await _sessions.RunAsync(model, operate => RunImageAsync(operate, type, image, parametersJson, cancellationToken), cancellationToken);
        }
        await using var operate = new IdentityOperate(new IdentityData
        {
            SN = PublicHandler.DefaultSN + "-validation",
            Hardware = createProvider(Path.Combine(model.path ?? "", model.name ?? "")),
            IdentifyType = type,
        });
        return await RunImageAsync(operate, type, image, parametersJson, cancellationToken);
    }

    /// <summary>将每张图的新参数交给与已登记类型对应的强类型入口，支持取消排队。</summary>
    /// <param name="operate">本次借用的识别会话。</param>
    /// <param name="type">模型登记的任务类型。</param>
    /// <param name="image">本次请求的图片字节。</param>
    /// <param name="parametersJson">本次请求的 JSON 参数。</param>
    /// <param name="cancellationToken">识别调用的取消令牌。</param>
    /// <returns>强类型推理入口返回的操作结果。</returns>
    private static Task<OperateResult> RunImageAsync(IdentityOperate operate, OnnxType type, byte[] image, string parametersJson, CancellationToken cancellationToken)
        => type switch
        {
            OnnxType.Segmentation => operate.RunAsync(SetImage<SegmentationData>(parametersJson, image), cancellationToken),
            OnnxType.Classification => operate.RunAsync(SetImage<ClassificationData>(parametersJson, image), cancellationToken),
            OnnxType.ObbDetection => operate.RunAsync(SetImage<ObbDetectionData>(parametersJson, image), cancellationToken),
            OnnxType.PoseEstimation => operate.RunAsync(SetImage<PoseEstimationData>(parametersJson, image), cancellationToken),
            _ => operate.RunAsync(SetImage<ObjectDetectionData>(parametersJson, image), cancellationToken),
        };

    /// <summary>反序列化当前参数并通过统一输入接口绑定原图。</summary>
    /// <typeparam name="T">对应模型的识别输入类型。</typeparam>
    /// <param name="json">识别参数 JSON。</param>
    /// <param name="image">借用的编码图片数据。</param>
    /// <returns>只用于本次调用的输入对象。</returns>
    private static T SetImage<T>(string json, byte[] image) where T : class, Snet.Yolo.Server.@interface.IData, new()
    {
        var input = JsonSerializer.Deserialize<T>(json, JsonOptions) ?? new T();
        input.File = image;
        return input;
    }
}
