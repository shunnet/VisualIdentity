// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2023-2026 Niklas Swärd
// https://github.com/NickSwardh/YoloDotNet

using SkiaSharp;
using Snet.Yolo.Server.yolo.Configuration;
using Snet.Yolo.Server.yolo.Exceptions;
using Snet.Yolo.Server.yolo.Core;
using Snet.Yolo.Server.yolo.Models;
using Snet.Yolo.Server.yolo.Modules.Interfaces;
using Snet.Yolo.Server.yolo.Utils;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
namespace Snet.Yolo.Server.yolo.Modules.V8
{
    internal class SegmentationModuleV8 : ISegmentationModule
    {
        private readonly YoloCore _yoloCore;
        private readonly ObjectDetectionModuleV8 _objectDetectionModule;
        private readonly float _scalingFactorW;
        private readonly float _scalingFactorH;
        private readonly int _maskWidth;
        private readonly int _maskHeight;
        private readonly int _elements;
        private readonly int _predictions;
        private readonly int _outputShapeMaskChannels;

        public OnnxModel OnnxModel => _yoloCore.OnnxModel;

        // Represents a fixed-size float buffer of 32 elements for mask weights.
        // Uses the InlineArray attribute to avoid heap allocations entirely.
        // This structure is stack-allocated when used inside methods or structs,
        // making it ideal for high-performance scenarios where per-frame allocations must be avoided.
        [InlineArray(32)]
        internal struct MaskWeights32
        {
            private float _mask;
        }

        public SegmentationModuleV8(YoloCore yoloCore)
        {
            _yoloCore = yoloCore;
            if (_yoloCore.OnnxModel.OutputShapes.Count < 2)
                throw new YoloDotNetModelException("Segmentation requires detection and prototype outputs.");

            // Get input shape from ONNX model. Format NCHW: [Batch (B), Channels (C), Height (H), Width (W)]
            var inputShape = _yoloCore.OnnxModel.InputShapes.ElementAt(0).Value;

            // Get output shape from ONNX model. Format: [Batch, Attributes, Predictions]
            var outputShape = _yoloCore.OnnxModel.OutputShapes.ElementAt(0).Value;

            // Get output shape from ONNX model. Format: [Batch (B), Channels (C), Height (H), Width (W)]
            var outputShapeMask = _yoloCore.OnnxModel.OutputShapes.ElementAt(1).Value;

            // MaskWeights32 与像素点积固定为 32 通道，必须在第一帧前拒绝不兼容的模型。
            if (outputShapeMask.Length != 4 || outputShapeMask[1] != 32 ||
                outputShapeMask[2] <= 0 || outputShapeMask[3] <= 0 ||
                outputShape.Length != 3 || outputShape[1] != 36 + _yoloCore.OnnxModel.Labels.Length)
                throw new YoloDotNetModelException("Expected 32 mask channels and matching segmentation weights.");

            _objectDetectionModule = new ObjectDetectionModuleV8(_yoloCore);
            _maskHeight = outputShapeMask[2];
            _maskWidth = outputShapeMask[3];

            _elements = _yoloCore.OnnxModel.Labels.Length + 4; // 4 = the boundingbox dimension (x, y, width, height)
            _predictions = outputShape[2];
            _outputShapeMaskChannels = outputShapeMask[1];

            // Get model input width and height
            var inputHeight = inputShape[2];
            var inputWidth = inputShape[3];

            // Calculate scaling factor for downscaling boundingboxes to segmentation pixelmask proportions
            _scalingFactorW = (float)_maskWidth / inputWidth;
            _scalingFactorH = (float)_maskHeight / inputHeight;

        }

        public List<Segmentation> ProcessImage<T>(T image, double confidence, double pixelConfidence, double iou, SKRectI? roi = null)
        {
            using var inferenceResult = _yoloCore.Run(image, roi);
            var detections = RunSegmentation(inferenceResult, confidence, pixelConfidence, iou);

            return YoloCore.InferenceResultsToType(detections, roi, r => (Segmentation)r);
        }

        private ObjectResult[] RunSegmentation(InferenceResult inferenceResult, double confidence, double pixelConfidence, double iou)
        {
            if (inferenceResult.OrtSpan0.Length < checked((_elements + 32) * _predictions) ||
                inferenceResult.OrtSpan1.Length < checked(32 * _maskWidth * _maskHeight))
                throw new YoloDotNetModelException("The segmentation mask tensor is shorter than its declared shape.");
            var boundingBoxes = _objectDetectionModule.ObjectDetection(inferenceResult, confidence, iou);

            var ortSpan0 = inferenceResult.OrtSpan0;
            var ortSpan1 = inferenceResult.OrtSpan1;

            foreach (var box in boundingBoxes)
            {
                var pixelMaskInfo = new SKImageInfo(box.BoundingBox.Width, box.BoundingBox.Height, SKColorType.Gray8, SKAlphaType.Opaque);
                var downScaledBoundingBox = DownscaleBoundingBoxToSegmentationOutput(box.BoundingBoxUnscaled);

                // 1) Get weights
                var maskWeights = GetMaskWeightsFromBoundingBoxArea(box, ortSpan0);

                // 2) Apply pixelmask based on mask-weights to canvas
                using var pixelMaskBitmap = new SKBitmap(_maskWidth, _maskHeight, SKColorType.Gray8, SKAlphaType.Opaque);
                ApplySegmentationPixelMask(pixelMaskBitmap, box.BoundingBoxUnscaled, ortSpan1, maskWeights);

                // 3) Crop downscaled boundingbox from the pixelmask canvas
                using var cropped = new SKBitmap();
                if (!pixelMaskBitmap.ExtractSubset(cropped, downScaledBoundingBox))
                    throw new YoloDotNetModelException("The segmentation crop is outside the prototype mask.");

                // 4) Upscale cropped pixelmask to original boundingbox size. For smother edges, use an appropriate resampling method!
                using var resizedCrop = new SKBitmap(pixelMaskInfo);

                // Use AVX2-optimized upscaling if supported; otherwise, fall back to SkiaSharp's ScalePixels.
                if (Avx2.IsSupported)
                    Avx2LinearResizer.ScalePixels(cropped, resizedCrop);
                else
                    cropped.ScalePixels(resizedCrop, ImageConfig.SegmentationResamplingOptions);

                // 5) Pack the upscaled pixel mask into a compact bit array (1 bit per pixel)
                // for cleaner, memory-efficient storage of the mask in the detection box.
                box.BitPackedPixelMask = PackUpscaledMaskToBitArray(resizedCrop, pixelConfidence);
            }

            return boundingBoxes;
        }

        private MaskWeights32 GetMaskWeightsFromBoundingBoxArea(ObjectResult box, ReadOnlySpan<float> ortSpan0)
        {
            MaskWeights32 maskWeights = default;

            var maskOffset = box.BoundingBoxIndex + (_predictions * _elements);

            for (var m = 0; m < _outputShapeMaskChannels; m++, maskOffset += _predictions)
                maskWeights[m] = ortSpan0[maskOffset];

            return maskWeights;
        }

        private SKRectI DownscaleBoundingBoxToSegmentationOutput(SKRect box)
        {
            int left = (int)Math.Floor(box.Left * _scalingFactorW);
            int top = (int)Math.Floor(box.Top * _scalingFactorH);
            int right = (int)Math.Ceiling(box.Right * _scalingFactorW);
            int bottom = (int)Math.Ceiling(box.Bottom * _scalingFactorH);

            // Clamp to mask bounds (important!)
            left = Math.Clamp(left, 0, _maskWidth - 1);
            top = Math.Clamp(top, 0, _maskHeight - 1);
            right = Math.Clamp(right, 0, _maskWidth);
            bottom = Math.Clamp(bottom, 0, _maskHeight);

            return new SKRectI(left, top, right, bottom);
        }

        unsafe void ApplySegmentationPixelMask(SKBitmap bitmap, SKRect bbox, ReadOnlySpan<float> outputOrtSpan, MaskWeights32 maskWeights)
        {
            var scaledBoundingBox = DownscaleBoundingBoxToSegmentationOutput(bbox);

            int startX = Math.Max(0, (int)scaledBoundingBox.Left);
            int endX = Math.Min(_maskWidth, (int)scaledBoundingBox.Right);
            int startY = Math.Max(0, (int)scaledBoundingBox.Top);
            int endY = Math.Min(_maskHeight, (int)scaledBoundingBox.Bottom);

            int stride = bitmap.RowBytes;
            byte* ptr = (byte*)bitmap.GetPixels().ToPointer();

            for (int y = startY; y < endY; y++)
            {
                byte* row = ptr + y * stride;

                for (int x = startX; x < endX; x++)
                {
                    float pixelWeight = 0;
                    int offset = x + y * _maskWidth;

                    for (int p = 0; p < 32; p++, offset += _maskWidth * _maskHeight)
                        pixelWeight += outputOrtSpan[offset] * maskWeights[p];

                    pixelWeight = YoloCore.Sigmoid(pixelWeight);
                    row[x] = (byte)(pixelWeight * 255); // write directly to Gray8 bitmap
                }
            }
        }

        /// <summary>按实际行跨度读取 Gray8 掩码，输出位序连续，不包含填充字节。</summary>
        private byte[] PackUpscaledMaskToBitArray(SKBitmap resizedBitmap, double confidenceThreshold)
        {
            var width = resizedBitmap.Width;
            var height = resizedBitmap.Height;
            var bytes = new byte[(checked(width * height) - 1) / 8 + 1];
            var pixels = resizedBitmap.GetPixelSpan();
            for (int y = 0; y < height; y++)
            {
                var row = pixels.Slice(y * resizedBitmap.RowBytes, width);
                for (int x = 0; x < width; x++)
                {
                    var index = y * width + x;
                    if (YoloCore.CalculatePixelConfidence(row[x]) > confidenceThreshold)
                        bytes[index >> 3] |= (byte)(1 << (index & 7));
                }
            }
            return bytes;
        }

        public void Dispose()
        {
            _objectDetectionModule?.Dispose();
            _yoloCore?.Dispose();

            GC.SuppressFinalize(this);
        }
    }
}
