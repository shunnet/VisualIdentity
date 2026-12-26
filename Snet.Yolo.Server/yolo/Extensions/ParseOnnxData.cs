// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2023-2026 Niklas Swärd
// https://github.com/NickSwardh/YoloDotNet

using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Snet.Yolo.Server.yolo.Enums;
using Snet.Yolo.Server.yolo.Exceptions;
using Snet.Yolo.Server.yolo.Models;
using System.Globalization;
using System.Text.RegularExpressions;
namespace Snet.Yolo.Server.yolo.Extensions
{
    /// <summary>Parses runtime ONNX metadata into YoloDotNet model metadata.</summary>
    public static class ParseOnnxData
    {
        /// <summary>从运行时会话或已有元数据快照解析模型，不依赖运行时反射或属性名约定。</summary>
        /// <param name="onnxData">原生 <see cref="InferenceSession"/> 或提供输入输出形状、数据类型及自定义元数据的 <see cref="OnnxModel"/>。</param>
        /// <returns>具有独立维度数组、元数据字典和标签的模型快照。</returns>
        public static OnnxModel ParseOnnx(this object onnxData)
        {
            // 保留执行提供程序通过 object 暴露的会话入口，两条读取路径共用相同的模型校验。
            var (inputs, outputs, metadata, dataType) = onnxData switch
            {
                InferenceSession session => ReadSession(session),
                OnnxModel model => CopyMetadata(model),
                _ => throw new YoloDotNetModelException("Expected an ONNX Runtime session or an OnnxModel metadata snapshot.")
            };

            return new OnnxModel
            {
                InputShapes = inputs,
                OutputShapes = outputs,
                CustomMetaData = metadata,
                ModelDataType = dataType,
                ModelType = GetModelType(GetRequiredMetadata(metadata, "task")),
                ModelVersion = GetModelVersion(GetRequiredMetadata(metadata, "description")),
                Labels = MapLabelsAndColors(GetRequiredMetadata(metadata, "names")),
                InputShapeSize = CalculateTotalInputShapeSize(inputs.Single().Value)
            };
        }

        #region Helper Methods
        /// <summary>YOLO 推理模块只接受单个图像输入，读取张量前先校验两类来源的输入数。</summary>
        private static void ValidateInputCount(int count)
        {
            if (count != 1)
                throw new YoloDotNetModelException($"YOLO models must define exactly one image input; found {count}.");
        }

        /// <summary>按运行时报告的顺序读取张量，保留输出顺序并将输入维度扩展为 Int64。</summary>
        private static (Dictionary<string, long[]> Inputs, Dictionary<string, int[]> Outputs,
            Dictionary<string, string> Metadata, ModelDataType DataType) ReadSession(InferenceSession session)
        {
            try
            {
                var inputs = session.InputMetadata;
                ValidateInputCount(inputs.Count);
                var input = inputs.Single();
                var elementType = input.Value.ElementDataType;
                var dataType = elementType switch
                {
                    TensorElementType.Float => ModelDataType.Float,
                    TensorElementType.Float16 => ModelDataType.Float16,
                    _ => throw new YoloDotNetModelException($"Unsupported model input element type '{elementType}'.")
                };

                return (
                    new() { [input.Key] = Array.ConvertAll(input.Value.Dimensions, static dimension => (long)dimension) },
                    session.OutputMetadata.ToDictionary(static item => item.Key, static item => item.Value.Dimensions.ToArray()),
                    new(session.ModelMetadata.CustomMetadataMap, StringComparer.Ordinal),
                    dataType);
            }
            catch (Exception ex) when (ex is not YoloDotNetModelException)
            {
                throw new YoloDotNetModelException("Failed to read ONNX session metadata.", ex);
            }
        }

        /// <summary>允许外部提供已读取的模型元数据，重新计算派生字段，避免信任过期的标签和输入元素总数。</summary>
        private static (Dictionary<string, long[]> Inputs, Dictionary<string, int[]> Outputs,
            Dictionary<string, string> Metadata, ModelDataType DataType) CopyMetadata(OnnxModel model)
        {
            if (model.InputShapes is null || model.OutputShapes is null || model.CustomMetaData is null ||
                model.InputShapes.Values.Any(static shape => shape is null) ||
                model.OutputShapes.Values.Any(static shape => shape is null))
                throw new YoloDotNetModelException("The ONNX metadata snapshot is incomplete.");
            ValidateInputCount(model.InputShapes.Count);
            if (model.ModelDataType is not (ModelDataType.Float or ModelDataType.Float16))
                throw new YoloDotNetModelException($"Unsupported model input element type '{model.ModelDataType}'.");

            return (
                model.InputShapes.ToDictionary(static item => item.Key, static item => item.Value.ToArray()),
                model.OutputShapes.ToDictionary(static item => item.Key, static item => item.Value.ToArray()),
                new(model.CustomMetaData, StringComparer.Ordinal),
                model.ModelDataType);
        }

        /// <summary>
        /// Maps ONNX labels to corresponding colors for visualization.
        /// </summary>
        internal static LabelModel[] MapLabelsAndColors(string onnxLabelData)
        {
            if (string.IsNullOrWhiteSpace(onnxLabelData))
                throw new YoloDotNetModelException("The ONNX 'names' metadata is empty.");

            var matches = Regex.Matches(
                onnxLabelData,
                @"(?<id>\d+)\s*:\s*['""](?<name>.*?)['""]",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1));

            if (matches.Count == 0)
                throw new YoloDotNetModelException("The ONNX 'names' metadata has an unsupported format.");

            var labels = matches
                .Select(match => new LabelModel
                {
                    Index = int.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture),
                    Name = match.Groups["name"].Value
                })
                .OrderBy(label => label.Index)
                .ToArray();

            if (labels.Select(label => label.Index).Distinct().Count() != labels.Length)
                throw new YoloDotNetModelException("The ONNX 'names' metadata contains duplicate label indexes.");
            if (labels.Where((label, position) => label.Index != position).Any())
                throw new YoloDotNetModelException("The ONNX 'names' metadata must contain contiguous indexes starting at zero.");

            return labels;
        }

        /// <summary>Gets a required metadata value or throws a model-specific validation error.</summary>
        private static string GetRequiredMetadata(IReadOnlyDictionary<string, string> metadata, string key)
            => metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : throw new YoloDotNetModelException($"Required ONNX metadata '{key}' is missing or empty.");

        /// <summary>
        /// Calculates the total number of elements in a tensor based on its shape dimensions.
        /// </summary>
        internal static int CalculateTotalInputShapeSize(long[] shape)
        {
            if (shape.Length == 0)
                return 0;

            long shapeSize = 1;

            foreach (var dimension in shape)
            {
                if (dimension <= 0)
                    throw new YoloDotNetException(
                        $"All shape dimensions must be positive. Found invalid value: {dimension}",
                        nameof(shape));

                shapeSize = checked(shapeSize * dimension);
            }

            if (shapeSize > int.MaxValue)
                throw new YoloDotNetException("The input tensor contains too many elements.", nameof(shape));

            return (int)shapeSize;
        }

        internal static ModelType GetModelType(string modelType) => modelType.Trim().ToLowerInvariant() switch
        {
            "classify" => ModelType.Classification,
            "detect" => ModelType.ObjectDetection,
            "obb" => ModelType.ObbDetection,
            "pose" => ModelType.PoseEstimation,
            "segment" => ModelType.Segmentation,
            "semantic" => ModelType.SemanticSegmentation,
            "depth" => ModelType.DepthEstimation,
            _ => throw new YoloDotNetModelException($"Unsupported ONNX task '{modelType}'.")
        };

        /// <summary>
        /// Get ONNX model version
        /// </summary>
        internal static ModelVersion GetModelVersion(string modelDescription) => modelDescription.Trim().ToLowerInvariant() switch
        {
            // YOLO WorldV2 metadata commonly also starts with a regular YOLO version.
            var version when version.Contains("worldv2", StringComparison.Ordinal) => ModelVersion.WORLDV2,

            // YOLOv5
            var version when version.StartsWith("ultralytics yolov5") => ModelVersion.V5U,

            // YOLOv8
            var version when version.StartsWith("ultralytics yolov8") => ModelVersion.V8,
            var version when version.StartsWith("ultralytics yoloe-v8") => ModelVersion.V8E,

            // YOLOv9
            var version when version.StartsWith("ultralytics yolov9") => ModelVersion.V9,

            // YOLOv10
            var version when version.StartsWith("ultralytics yolov10") => ModelVersion.V10,

            // YOLOv11
            var version when version.StartsWith("ultralytics yolo11") => ModelVersion.V11,      // Note the missing v in Yolo11
            var version when version.StartsWith("ultralytics yoloe-11") => ModelVersion.V11E,   // Note the missing v in Yoloe-11

            // YOLOv12
            var version when version.StartsWith("ultralytics yolov12") => ModelVersion.V12,

            // YOLOv26
            var version when version.StartsWith("ultralytics yoloe-26") => ModelVersion.V26E,
            var version when version.StartsWith("ultralytics yolo26") => ModelVersion.V26,

            // RT-DETR
            var version when version.StartsWith("ultralytics rt-detr") => ModelVersion.RTDETR,

            // Fallback: if version metadata is missing, treat the model as YOLOv8.
            var version when version.StartsWith("ultralytics") && !version.Contains("yolo") => ModelVersion.V8,

            _ => throw new YoloDotNetModelException("Onnx model not supported!")
        };
        #endregion
    }
}
