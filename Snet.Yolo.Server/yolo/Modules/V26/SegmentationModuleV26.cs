// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Niklas Swärd
// https://github.com/NickSwardh/YoloDotNet

using SkiaSharp;
using Snet.Yolo.Server.yolo.Configuration;
using Snet.Yolo.Server.yolo.Core;
using Snet.Yolo.Server.yolo.Enums;
using Snet.Yolo.Server.yolo.Exceptions;
using Snet.Yolo.Server.yolo.Models;
using Snet.Yolo.Server.yolo.Modules.Interfaces;
using Snet.Yolo.Server.yolo.Modules.V8;
using Snet.Yolo.Server.yolo.Utils;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
namespace Snet.Yolo.Server.yolo.Modules.V26
{
    internal class SegmentationModuleV26 : ISegmentationModule
    {
        // Represents a fixed-size float buffer of 32 elements for mask weights.
        // Uses the InlineArray attribute to avoid heap allocations entirely.
        // This structure is stack-allocated when used inside methods or structs,
        // making it ideal for high-performance scenarios where per-frame allocations must be avoided.
        [InlineArray(32)]
        internal struct MaskWeights32
        {
            private float _mask;
        }

        private readonly YoloCore _yoloCore;
        private readonly SegmentationModuleV8? _rawModule;
        private readonly float _scalingFactorW;
        private readonly float _scalingFactorH;
        private readonly int _maskWidth;
        private readonly int _maskHeight;
        private readonly int _predictions;
        private readonly int _outputShapeMaskChannels;

        public OnnxModel OnnxModel => _yoloCore.OnnxModel;


        public SegmentationModuleV26(YoloCore yoloCore)
        {
            _yoloCore = yoloCore;
            // Get input shape from ONNX model. Format NCHW: [Batch (B), Channels (C), Height (H), Width (W)]
            var inputShape = _yoloCore.OnnxModel.InputShapes.ElementAt(0).Value;

            if (_yoloCore.OnnxModel.OutputShapes.Count < 2)
                throw new YoloDotNetModelException("Segmentation models must define detection and mask outputs.");

            // Get output shape from ONNX model. Format: [Batch, Attributes, Predictions]
            var outputShape = _yoloCore.OnnxModel.OutputShapes.ElementAt(0).Value;

            var outputLayout = Yolo26OutputLayoutResolver.Resolve(
                outputShape,
                _yoloCore.OnnxModel.Labels.Length + 4 + 32,
                6 + 32,
                "segmentation");

            if (outputLayout == Yolo26OutputLayout.Raw)
            {
                _rawModule = new SegmentationModuleV8(_yoloCore);
                return;
            }

            // Get output shape from ONNX model. Format: [Batch (B), Channels (C), Height (H), Width (W)]
            var outputShapeMask = _yoloCore.OnnxModel.OutputShapes.ElementAt(1).Value;
            if (outputShape.Length != 3 || outputShapeMask.Length != 4 || outputShapeMask[1] != 32)
                throw new YoloDotNetModelException("Segmentation outputs must have shapes [batch, predictions, attributes] and [batch, 32, height, width].");

            // Get model pixel mask widh and height
            _maskHeight = outputShapeMask[2];
            _maskWidth = outputShapeMask[3];

            _predictions = outputShape[2];
            _outputShapeMaskChannels = outputShapeMask[1];
            if (_predictions != 6 + _outputShapeMaskChannels)
                throw new YoloDotNetModelException("Each segmentation detection must contain six values followed by one weight per mask channel.");

            // Get model input width and height
            var inputHeight = inputShape[2];
            var inputWidth = inputShape[3];

            // Calculate scaling factor for downscaling boundingboxes to segmentation pixelmask proportions
            _scalingFactorW = (float)_maskWidth / inputWidth;
            _scalingFactorH = (float)_maskHeight / inputHeight;

        }

        public List<Segmentation> ProcessImage<T>(T image, double confidence, double pixelConfidence, double iou, SKRectI? roi = null)
        {
            if (_rawModule is not null)
                return _rawModule.ProcessImage(image, confidence, pixelConfidence, iou, roi);

            using var inferenceResult = _yoloCore.Run(image, roi);
            var detections = RunSegmentation(inferenceResult, confidence, pixelConfidence);

            return YoloCore.InferenceResultsToType(detections, roi, r => (Segmentation)r);
        }

        private ObjectResult[] RunSegmentation(InferenceResult inferenceResult, double confidenceThreshold, double pixelConfidence)
        {
            var imageSize = inferenceResult.ImageOriginalSize;
            var ortSpan = inferenceResult.OrtSpan0;

            var ortSpan1 = inferenceResult.OrtSpan1;

            var (xPad, yPad, xGain, yGain) = _yoloCore.CalculateGain(imageSize);

            int validBoxCount = 0;
            var rowCount = ortSpan.Length / _predictions;

            MaskWeights32 maskWeights = default;

            var expectedMaskValues = checked(_outputShapeMaskChannels * _maskWidth * _maskHeight);
            if (ortSpan1.Length < expectedMaskValues)
                throw new YoloDotNetModelException("The segmentation mask tensor is shorter than its declared shape.");

            // 校验成功后再租用，异常路径也必须归还候选缓冲区。
            var boxes = ArrayPool<ObjectResult>.Shared.Rent(rowCount);
            try
            {
                for (var row = 0; row < rowCount; row++)
                {
                    var i = row * _predictions;
                    var confidence = ortSpan[i + 4];

                    // Early exit before reading other values
                    if (!float.IsFinite(confidence) || confidence < confidenceThreshold)
                        continue;

                    var x = ortSpan[i];
                    var y = ortSpan[i + 1];
                    var w = ortSpan[i + 2];
                    var h = ortSpan[i + 3];
                    if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(w) || !float.IsFinite(h))
                        continue;
                    var labelIndex = ortSpan[i + 5];
                    if (!float.IsInteger(labelIndex) || labelIndex < 0 || labelIndex >= _yoloCore.OnnxModel.Labels.Length)
                        continue;

                    int xMin, yMin, xMax, yMax;
                    var offset = i + 6;

                    // Remaining 32 values are mask weights.
                    // Read mask weights for this bounding box
                    for (int k = 0; k < 32; k++)
                    {
                        maskWeights[k] = ortSpan[offset + k];
                    }

                    // Calculate bounding box coordinates adjusted for scaling and padding
                    if (_yoloCore.YoloOptions.ImageResize == ImageResize.Proportional)
                    {
                        xMin = (int)((x - xPad) * xGain);
                        yMin = (int)((y - yPad) * xGain);
                        xMax = (int)((w - xPad) * xGain);
                        yMax = (int)((h - yPad) * xGain);
                    }
                    // Stretched scaling
                    else
                    {
                        xMin = (int)((x) / xGain);
                        yMin = (int)((y) / yGain);
                        xMax = (int)((w) / xGain);
                        yMax = (int)((h) / yGain);
                    }

                    xMin = Math.Clamp(xMin, 0, imageSize.Width - 1);
                    yMin = Math.Clamp(yMin, 0, imageSize.Height - 1);
                    xMax = Math.Clamp(xMax, 0, imageSize.Width);
                    yMax = Math.Clamp(yMax, 0, imageSize.Height);
                    if (xMax <= xMin || yMax <= yMin)
                        continue;

                    var boundingBox = new SKRectI(xMin, yMin, xMax, yMax);
                    var boundingBoxUnscaled = new SKRectI((int)x, (int)y, (int)w, (int)h);

                    boxes[validBoxCount] = new ObjectResult
                    {
                        Label = _yoloCore.OnnxModel.Labels[(int)labelIndex],
                        Confidence = confidence,
                        BoundingBox = boundingBox,
                        BoundingBoxUnscaled = boundingBoxUnscaled,
                        BoundingBoxIndex = i
                    };

                    // Create target imageinfo for the upscaled mask using the returned BoundingBox size (original image coords).
                    // That ensures PackUpscaledMaskToBitArray() produces bitarrays matching the dimensions used when unpacking/drawing.
                    var pixelMaskInfo = new SKImageInfo(boundingBox.Width, boundingBox.Height, SKColorType.Gray8, SKAlphaType.Opaque);

                    // Downscale the model/input bbox into the model's mask resolution (mask canvas coordinates).
                    var downScaledBoundingBox = DownscaleBoundingBoxToSegmentationOutput(boundingBoxUnscaled);

                    // Apply pixelmask to the full mask canvas (model mask resolution)
                    using var pixelMaskBitmap = new SKBitmap(_maskWidth, _maskHeight, SKColorType.Gray8, SKAlphaType.Opaque);
                    ApplySegmentationPixelMask(pixelMaskBitmap, boundingBoxUnscaled, ortSpan1, maskWeights);

                    // Crop the region in mask resolution
                    using var cropped = new SKBitmap();
                    if (!pixelMaskBitmap.ExtractSubset(cropped, downScaledBoundingBox))
                        throw new YoloDotNetException("Failed to crop the segmentation mask.");

                    // Upscale the cropped mask directly to the final bounding box (original image size)
                    using var resizedCrop = new SKBitmap(pixelMaskInfo);

                    if (Avx2.IsSupported)
                        Avx2LinearResizer.ScalePixels(cropped, resizedCrop);
                    else
                        cropped.ScalePixels(resizedCrop, ImageConfig.SegmentationResamplingOptions);

                    // Pack the upscaled mask (now matches returned BoundingBox dimensions)
                    boxes[validBoxCount].BitPackedPixelMask = PackUpscaledMaskToBitArray(resizedCrop, pixelConfidence);

                    validBoxCount++;
                }

                return boxes.AsSpan(0, validBoxCount).ToArray();

            }
            finally
            {
                // Return rented array
                ArrayPool<ObjectResult>.Shared.Return(boxes, clearArray: true);
            }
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

        unsafe private byte[] PackUpscaledMaskToBitArray(SKBitmap resizedBitmap, double confidenceThreshold)
        {
            IntPtr resizedPtr = resizedBitmap.GetPixels();
            if (resizedPtr == IntPtr.Zero)
                throw new YoloDotNetException("The resized segmentation mask has no pixel buffer.");
            byte* resizedPixelData = (byte*)resizedPtr.ToPointer();

            var totalPixels = resizedBitmap.Width * resizedBitmap.Height;
            var bytes = new byte[CalculateBitMaskSize(totalPixels)];

            // Use bit-packing to efficiently store 8 pixels per byte (1 bit per pixel), 
            // significantly reducing memory usage compared to storing each pixel individually.
            for (int y = 0; y < resizedBitmap.Height; y++)
            {
                var row = resizedPixelData + y * resizedBitmap.RowBytes;
                for (int x = 0; x < resizedBitmap.Width; x++)
                {
                    var i = y * resizedBitmap.Width + x;
                    var pixel = row[x];

                    var confidence = YoloCore.CalculatePixelConfidence(pixel);

                    if (confidence > confidenceThreshold)
                    {
                        int byteIndex = i >> 3;
                        int bitIndex = i & 0b0111;

                        bytes[byteIndex] |= (byte)(1 << bitIndex);
                    }
                }
            }

            return bytes;
        }

        private static int CalculateBitMaskSize(int totalPixels) => (totalPixels + 7) / 8;

        public void Dispose()
        {
            if (_rawModule is not null)
                _rawModule.Dispose();
            else
                _yoloCore.Dispose();

            GC.SuppressFinalize(this);
        }
    }
}
