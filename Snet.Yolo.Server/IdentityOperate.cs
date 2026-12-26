using SkiaSharp;
using Snet.Core.extend;
using Snet.Model.data;
using Snet.Yolo.Server.handler;
using Snet.Yolo.Server.@interface;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.models.@enum;
using Snet.Yolo.Server.yolo.Enums;

namespace Snet.Yolo.Server
{
    /// <summary>
    /// YOLO 视觉识别操作类，使用 Server 内置推理核心实现对象检测、图像分割、分类、姿态估计、定向检测等 AI 视觉任务。
    /// </summary>
    public class IdentityOperate : CoreUnify<IdentityOperate, IdentityData>, IIdentity, IDisposable, IAsyncDisposable
    {
        /// <summary>
        /// 识别操作<br/>
        /// 无参构造函数
        /// </summary>
        public IdentityOperate() : this(new IdentityData()) { }

        /// <summary>
        /// 识别操作<br/>
        /// 有参构造函数
        /// </summary>
        /// <param name="data">基础数据</param>
        public IdentityOperate(IdentityData data) : base(data) { }

        /// <inheritdoc/>
        protected override string CN => "视觉识别";

        /// <inheritdoc/>
        protected override string CD => "一个速度极快、功能齐全的 C# 库，用于使用 YOLOv5u–v26、YOLO-World 和 YOLO-E 模型进行实时物体检测、OBB、分割、分类、位姿估计和跟踪";

        /// <summary>
        /// 生命周期
        /// </summary>
        private readonly CancellationTokenSource tokenSource = new();

        /// <summary>
        /// yolo 对象<br/>
        /// https://github.com/NickSwardh/YoloDotNet
        /// </summary>
        private Snet.Yolo.Server.yolo.Yolo? _yolo;
        /// <summary>提供程序已交给 YOLO 模块，模块创建失败时也由模块工厂释放。</summary>
        private bool _providerTransferred;
        /// <summary>保护单个识别器的推理和释放，排队时支持取消。</summary>
        private readonly SemaphoreSlim _runLock = new(1, 1);
        /// <summary>首次开始释放时原子置位，阻止新请求进入会话。</summary>
        private int _disposeState;

        /// <summary>
        /// 初始化
        /// </summary>
        private Snet.Yolo.Server.yolo.Yolo Init()
        {
            if (_yolo == null)
            {
                ObjectDisposedException.ThrowIf(_providerTransferred, this);
                var provider = basics.Hardware ?? throw new InvalidOperationException("未配置模型执行提供程序。");
                _providerTransferred = true;
                _yolo = new Snet.Yolo.Server.yolo.Yolo(new Snet.Yolo.Server.yolo.Models.YoloOptions()
                {
                    ExecutionProvider = provider,
                    ImageResize = ImageResize.Proportional,
                });
            }
            return _yolo;
        }

        /// <summary>释放已加载的模型，或释放在解码、取消及参数错误时尚未移交的提供程序。</summary>
        private void DisposeInference()
        {
            if (_yolo is not null) { _yolo.Dispose(); _yolo = null; }
            else if (!_providerTransferred) { basics.Hardware?.Dispose(); }
        }

        /// <inheritdoc/>
        public async Task<OperateResult> RunAsync(IData data)
        {
            // 统一入口必须同时匹配请求与模型类型，错配时不解码图片，也不触碰推理提供程序。
            return (basics.IdentifyType, data) switch
            {
                (OnnxType.ObjectDetection, ObjectDetectionData request) => await RunAsync(request, tokenSource.Token),
                (OnnxType.Segmentation, SegmentationData request) => await RunAsync(request, tokenSource.Token),
                (OnnxType.Classification, ClassificationData request) => await RunAsync(request, tokenSource.Token),
                (OnnxType.PoseEstimation, PoseEstimationData request) => await RunAsync(request, tokenSource.Token),
                (OnnxType.ObbDetection, ObbDetectionData request) => await RunAsync(request, tokenSource.Token),
                _ => OperateResult.CreateFailureResult("识别类型错误")
            };
        }

        /// <summary>按原始分辨率解码并共享只读像素，供当前推理调用使用。</summary>
        /// <param name="bytes">调用期间保持稳定的编码图像。</param>
        /// <returns>持有像素引用的图像，由调用方释放。</returns>
        private static SKImage DecodeInferenceImage(byte[] bytes)
        {
            using var bitmap = ImageDecoder.Decode(bytes);
            // 推理只读取已摆正方向的像素，SKImage 可直接持有位图的像素引用。
            bitmap.SetImmutable();
            return SKImage.FromBitmap(bitmap);
        }

        /// <summary>在同一会话内串行执行识别，释放会话或调用方取消时可中断等待。</summary>
        /// <param name="action">持有会话期间执行的强类型识别操作。</param>
        /// <param name="token">本次请求的取消令牌。</param>
        /// <returns>识别操作返回的状态及数据。</returns>
        private async Task<OperateResult> RunSerializedAsync(Func<CancellationToken, Task<OperateResult>> action, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, tokenSource.Token);
            await _runLock.WaitAsync(linkedCancellation.Token);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
                return await action(linkedCancellation.Token);
            }
            finally { _runLock.Release(); }
        }

        /// <inheritdoc/>
        public Task<OperateResult> RunAsync(ClassificationData data, CancellationToken token) => RunSerializedAsync(async effectiveToken =>
        {
            await BegOperateAsync(effectiveToken);
            try
            {
                using var image = DecodeInferenceImage(data.File);
                var results = Init().RunClassification(image, data.Classes);
                var resultData = results.ToClassificationResultData();
                return await EndOperateAsync(true, resultData: resultData, token: effectiveToken);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, ex.Message, ex, token: effectiveToken);
            }
        }, token);

        /// <inheritdoc/>
        public Task<OperateResult> RunAsync(ObbDetectionData data, CancellationToken token) => RunSerializedAsync(async effectiveToken =>
        {
            await BegOperateAsync(effectiveToken);
            try
            {
                using var image = DecodeInferenceImage(data.File);
                var results = Init().RunObbDetection(image, data.Confidence, data.Iou);
                var resultData = results.ToObbDetectionResultData();
                return await EndOperateAsync(true, resultData: resultData, token: effectiveToken);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, ex.Message, ex, token: effectiveToken);
            }
        }, token);

        /// <inheritdoc/>
        public Task<OperateResult> RunAsync(ObjectDetectionData data, CancellationToken token)
            => RunAsync(data, image: null, token);

        /// <summary>运行目标检测；调用者提供只读图像时借用像素，否则从输入字节解码。</summary>
        /// <param name="data">识别参数及可选的编码图像。</param>
        /// <param name="image">调用期间保持有效的只读图像，所有权属于调用者。</param>
        /// <param name="token">取消会话排队或结果处理。</param>
        /// <returns>原图坐标中的识别结果。</returns>
        internal Task<OperateResult> RunAsync(ObjectDetectionData data, SKImage? image, CancellationToken token) => RunSerializedAsync(async effectiveToken =>
        {
            await BegOperateAsync(effectiveToken);
            try
            {
                using var decoded = image is null ? DecodeInferenceImage(data.File) : null;
                var results = Init().RunObjectDetection(image ?? decoded!, data.Confidence, data.Iou);
                var resultData = results.ToObjectDetectionResultData();
                return await EndOperateAsync(true, resultData: resultData, token: effectiveToken);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, ex.Message, ex, token: effectiveToken);
            }
        }, token);

        /// <inheritdoc/>
        public Task<OperateResult> RunAsync(PoseEstimationData data, CancellationToken token) => RunSerializedAsync(async effectiveToken =>
        {
            await BegOperateAsync(effectiveToken);
            try
            {
                using var image = DecodeInferenceImage(data.File);
                var results = Init().RunPoseEstimation(image, data.Confidence, data.Iou);
                var resultData = results.ToPoseEstimationResultData();
                return await EndOperateAsync(true, resultData: resultData, token: effectiveToken);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, ex.Message, ex, token: effectiveToken);
            }
        }, token);

        /// <inheritdoc/>
        public Task<OperateResult> RunAsync(SegmentationData data, CancellationToken token)
            => RunAsync(data, image: null, token);

        /// <summary>运行实例分割；调用者提供只读图像时借用像素，否则从输入字节解码。</summary>
        /// <param name="data">识别参数及可选的编码图像。</param>
        /// <param name="image">调用期间保持有效的只读图像，所有权属于调用者。</param>
        /// <param name="token">取消会话排队或结果处理。</param>
        /// <returns>原图坐标中的识别结果。</returns>
        internal Task<OperateResult> RunAsync(SegmentationData data, SKImage? image, CancellationToken token) => RunSerializedAsync(async effectiveToken =>
        {
            await BegOperateAsync(effectiveToken);
            try
            {
                using var decoded = image is null ? DecodeInferenceImage(data.File) : null;
                var results = Init().RunSegmentation(image ?? decoded!, data.Confidence, data.PixelConfidence, data.Iou);
                var resultData = results.ToSegmentationResultData();
                return await EndOperateAsync(true, resultData: resultData, token: effectiveToken);
            }
            catch (Exception ex)
            {
                return await EndOperateAsync(false, ex.Message, ex, token: effectiveToken);
            }
        }, token);

        /// <inheritdoc/>
        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0) { return; }
            tokenSource.Cancel();
            _runLock.Wait();
            try
            {
                DisposeInference();
            }
            finally { _runLock.Release(); }
            base.Dispose();
            tokenSource.Dispose();
            _runLock.Dispose();
        }

        /// <inheritdoc/>
        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0) { return; }
            await tokenSource.CancelAsync();
            await _runLock.WaitAsync();
            try
            {
                DisposeInference();
            }
            finally { _runLock.Release(); }
            await base.DisposeAsync();
            tokenSource.Dispose();
            _runLock.Dispose();
        }
    }
}
