using Snet.Yolo.Server.anomalib;
using Snet.Yolo.Server.inference;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.sam;
using System.Text.Json.Serialization;

namespace Snet.Yolo.Server;

/// <summary>
/// 预生成推理参数与落盘文件的 JSON 元数据，保证裁剪发布时仍能找到构造函数和属性。
/// 各格式保留自己的命名、数值及未知字段规则，默认选项仅供原本使用默认格式的文件使用。
/// </summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(AnomalibModelManifest))]
[JsonSerializable(typeof(AnomalibModelRegistry.RegistrationMarker))]
[JsonSerializable(typeof(AnomalibParityResult))]
[JsonSerializable(typeof(AnomalibRunMetricsFile))]
[JsonSerializable(typeof(OnnxRuntimeSettings))]
[JsonSerializable(typeof(SamModelStore.SavedState))]
[JsonSerializable(typeof(ObjectDetectionData))]
[JsonSerializable(typeof(ClassificationData))]
[JsonSerializable(typeof(ObbDetectionData))]
[JsonSerializable(typeof(PoseEstimationData))]
[JsonSerializable(typeof(SegmentationData))]
internal sealed partial class ServerJsonContext : JsonSerializerContext
{
}
