// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2023-2026 Niklas Swärd
// https://github.com/NickSwardh/YoloDotNet

using SkiaSharp;
using Snet.Yolo.Server.yolo.Core;
using Snet.Yolo.Server.yolo.Exceptions;
using Snet.Yolo.Server.yolo.Models;
using Snet.Yolo.Server.yolo.Modules.Interfaces;
using Snet.Yolo.Server.yolo.Video;
using Snet.Yolo.Server.yolo.Video.Services;
namespace Snet.Yolo.Server.yolo
{
    /// <summary>
    /// Initializes a new instance of Snet.Yolo.Server.yolo.
    /// </summary>
    /// <param name="options">Options for initializing the YoloDotNet model.</param>
    public class Yolo(YoloOptions options) : IDisposable
    {
        #region Private fields
        private readonly IModule _detection = ModuleFactory.CreateModule(options);
        private FFmpegService? _ffmpegService;
        private readonly object _videoLock = new();
        private int _disposed;
        private int _modelDisposed;
        private bool _videoRunning;
        #endregion

        #region Public Fields
        /// <summary>Gets metadata for the loaded ONNX model.</summary>
        public OnnxModel OnnxModel => _detection.OnnxModel;
        /// <summary>Callback invoked when a decoded video frame is ready.</summary>
        public Action<SKBitmap, long>? OnVideoFrameReceived;

        /// <summary>Callback invoked when the video stream reaches its end.</summary>
        public Action? OnVideoEnd;
        #endregion

        #region Semantic Segmentation

        /// <summary>Runs dense semantic segmentation on a bitmap.</summary>
        /// <param name="img">The source bitmap.</param>
        /// <param name="roi">An optional region of interest.</param>
        /// <returns>A class map aligned to the processed source region.</returns>
        public SemanticSegmentation RunSemanticSegmentation(SKBitmap img, SKRectI? roi = null)
            => ((ISemanticSegmentationModule)_detection).ProcessImage(img, roi);

        /// <summary>Runs dense semantic segmentation on an image.</summary>
        /// <param name="img">The source image.</param>
        /// <param name="roi">An optional region of interest.</param>
        /// <returns>A class map aligned to the processed source region.</returns>
        public SemanticSegmentation RunSemanticSegmentation(SKImage img, SKRectI? roi = null)
            => ((ISemanticSegmentationModule)_detection).ProcessImage(img, roi);

        #endregion

        #region Depth Estimation

        /// <summary>Runs monocular depth estimation on a bitmap.</summary>
        /// <param name="img">The source bitmap.</param>
        /// <param name="roi">An optional region of interest.</param>
        /// <returns>A depth map aligned to the processed source region.</returns>
        public DepthEstimation RunDepthEstimation(SKBitmap img, SKRectI? roi = null)
            => ((IDepthEstimationModule)_detection).ProcessImage(img, roi);

        /// <summary>Runs monocular depth estimation on an image.</summary>
        /// <param name="img">The source image.</param>
        /// <param name="roi">An optional region of interest.</param>
        /// <returns>A depth map aligned to the processed source region.</returns>
        public DepthEstimation RunDepthEstimation(SKImage img, SKRectI? roi = null)
            => ((IDepthEstimationModule)_detection).ProcessImage(img, roi);

        #endregion

        #region Classification

        /// <summary>
        /// Run image classification on an Image.
        /// </summary>
        /// <param name="img">The SKBitmap to classify.</param>
        /// <param name="classes">The number of classes to return (default is 1).</param>
        /// <returns>A list of classification results.</returns>
        public List<Classification> RunClassification(SKBitmap img, int classes = 1)
            => ((IClassificationModule)_detection).ProcessImage(img, classes, 0, 0);

        /// <summary>
        /// Run image classification on an Image.
        /// </summary>
        /// <param name="img">The SKImage to classify.</param>
        /// <param name="classes">The number of classes to return (default is 1).</param>
        /// <returns>A list of classification results.</returns>
        public List<Classification> RunClassification(SKImage img, int classes = 1)
            => ((IClassificationModule)_detection).ProcessImage(img, classes, 0, 0);

        #endregion

        #region Object Detection

        /// <summary>
        /// Run object detection on an Image.
        /// </summary>
        /// <param name="img">The SKBitmap to obb detect.</param>
        /// <param name="confidence">The confidence threshold for detected objects (default is 0.2).</param>
        /// <param name="iou">IoU (Intersection Over Union) overlap threshold value for removing overlapping bounding boxes (default: 0.7).</param>
        /// <param name="roi">Optional region of interest within the image to focus detection on.</param>
        /// <returns>A list of classification results.</returns>
        public List<ObjectDetection> RunObjectDetection(SKBitmap img, double confidence = 0.2, double iou = 0.7, SKRectI? roi = null)
            => ((IObjectDetectionModule)_detection).ProcessImage(img, confidence, 0, iou, roi);

        /// <summary>
        /// Run object detection on an Image.
        /// </summary>
        /// <param name="img">The SKImage to obb detect.</param>
        /// <param name="confidence">The confidence threshold for detected objects (default is 0.2).</param>
        /// <param name="iou">IoU (Intersection Over Union) overlap threshold value for removing overlapping bounding boxes (default: 0.7).</param>
        /// <param name="roi">Optional region of interest within the image to focus detection on.</param>
        /// <returns>A list of classification results.</returns>
        public List<ObjectDetection> RunObjectDetection(SKImage img, double confidence = 0.2, double iou = 0.7, SKRectI? roi = null)
             => ((IObjectDetectionModule)_detection).ProcessImage(img, confidence, 0, iou, roi);

        #endregion

        #region OBB (Oriented Bounding Box)

        /// <summary>
        /// Run oriented bounding bBox detection on an image.
        /// </summary>
        /// <param name="img">The SKBitmap to obb detect.</param>
        /// <param name="confidence">The confidence threshold for detected objects (default is 0.2).</param>
        /// <param name="iou">IoU (Intersection Over Union) overlap threshold value for removing overlapping bounding boxes (default: 0.7).</param>
        /// <param name="roi">Optional region of interest within the image to focus detection on.</param>
        /// <returns>A list of Segmentation results.</returns>
        public List<OBBDetection> RunObbDetection(SKBitmap img, double confidence = 0.2, double iou = 0.7, SKRectI? roi = null)
            => ((IOBBDetectionModule)_detection).ProcessImage(img, confidence, 0, iou, roi);

        /// <summary>
        /// Run oriented bounding bBox detection on an image.
        /// </summary>
        /// <param name="img">The SKImage to obb detect.</param>
        /// <param name="confidence">The confidence threshold for detected objects (default is 0.2).</param>
        /// <param name="iou">IoU (Intersection Over Union) overlap threshold value for removing overlapping bounding boxes (default: 0.7).</param>
        /// <param name="roi">Optional region of interest within the image to focus detection on.</param>
        /// <returns>A list of Segmentation results.</returns>
        public List<OBBDetection> RunObbDetection(SKImage img, double confidence = 0.2, double iou = 0.7, SKRectI? roi = null)
            => ((IOBBDetectionModule)_detection).ProcessImage(img, confidence, 0, iou, roi);

        #endregion

        #region Segmentation

        /// <summary>
        /// Run segmentation on an image.
        /// </summary>
        /// <param name="img">The SKBitmap to segmentate.</param>
        /// <param name="confidence">The confidence threshold for detected objects (default is 0.2).</param>
        /// <param name="pixelConfedence">The mask pixel confidence threshold (default is 0.65).</param>
        /// <param name="iou">IoU (Intersection Over Union) overlap threshold value for removing overlapping bounding boxes (default: 0.7).</param>
        /// <param name="roi">Optional region of interest within the image to focus detection on.</param>
        /// <returns>A list of Segmentation results.</returns>
        public List<Segmentation> RunSegmentation(SKBitmap img, double confidence = 0.2, double pixelConfedence = 0.65, double iou = 0.7, SKRectI? roi = null)
            => ((ISegmentationModule)_detection).ProcessImage(img, confidence, pixelConfedence, iou, roi);

        /// <summary>
        /// Run segmentation on an image.
        /// </summary>
        /// <param name="img">The SKImage to segmentate.</param>
        /// <param name="confidence">The confidence threshold for detected objects (default is 0.2).</param>
        /// <param name="pixelConfedence">The mask pixel confidence threshold (default is 0.65).</param>
        /// <param name="iou">IoU (Intersection Over Union) overlap threshold value for removing overlapping bounding boxes (default: 0.7).</param>
        /// <param name="roi">Optional region of interest within the image to focus detection on.</param>
        /// <returns>A list of Segmentation results.</returns>
        public List<Segmentation> RunSegmentation(SKImage img, double confidence = 0.2, double pixelConfedence = 0.65, double iou = 0.7, SKRectI? roi = null)
            => ((ISegmentationModule)_detection).ProcessImage(img, confidence, pixelConfedence, iou, roi);

        #endregion

        #region Pose Estimation

        /// <summary>
        /// Run pose estimation on an image.
        /// </summary>
        /// <param name="img">The SKBitmap to pose estimate.</param>
        /// <param name="confidence">The confidence threshold for detected objects (default is 0.2).</param>
        /// <param name="iou">IoU (Intersection Over Union) overlap threshold value for removing overlapping bounding boxes (default: 0.7).</param>
        /// <param name="roi">Optional region of interest within the image to focus detection on.</param>
        /// <returns>A list of Segmentation results.</returns>
        public List<PoseEstimation> RunPoseEstimation(SKBitmap img, double confidence = 0.2, double iou = 0.7, SKRectI? roi = null)
            => ((IPoseEstimationModule)_detection).ProcessImage(img, confidence, 0, iou, roi);

        /// <summary>
        /// Run pose estimation on an image.
        /// </summary>
        /// <param name="img">The SKImage to pose estimate.</param>
        /// <param name="confidence">The confidence threshold for detected objects (default is 0.2).</param>
        /// <param name="iou">IoU (Intersection Over Union) overlap threshold value for removing overlapping bounding boxes (default: 0.7).</param>
        /// <param name="roi">Optional region of interest within the image to focus detection on.</param>
        /// <returns>A list of Segmentation results.</returns>
        public List<PoseEstimation> RunPoseEstimation(SKImage img, double confidence = 0.2, double iou = 0.7, SKRectI? roi = null)
            => ((IPoseEstimationModule)_detection).ProcessImage(img, confidence, 0, iou, roi);

        #endregion

        #region Video

        /// <summary>
        /// Initializes the video stream using the specified <see cref="VideoOptions"/> and sets up event handlers for frame processing and video completion.
        /// </summary>
        /// <param name="videoOptions"></param>
        public void InitializeVideo(VideoOptions videoOptions)
        {
            ArgumentNullException.ThrowIfNull(videoOptions);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var replacement = new FFmpegService(videoOptions, options)
            {
                OnFrameReady = (frame, frameIndex) => OnVideoFrameReceived?.Invoke(frame, frameIndex),
                OnVideoEnd = () => OnVideoEnd?.Invoke()
            };

            lock (_videoLock)
            {
                // 构造期间可能已启动处理或关闭模型，禁止替换仍在运行的服务。
                if (_disposed != 0 || _videoRunning)
                {
                    replacement.Dispose();
                    ObjectDisposedException.ThrowIf(_disposed != 0, this);
                    throw new InvalidOperationException("Stop video processing before replacing the video source.");
                }
                _ffmpegService?.Dispose();
                _ffmpegService = replacement;
            }
        }

        /// <summary>
        /// Retrieves a list of available video input devices detected on the current system.
        /// </summary>
        /// <exception cref="YoloDotNetVideoException"></exception>
        public static List<string> GetVideoDevices()
            => FFmpegService.GetVideoDevicesOnSystem() ?? throw new YoloDotNetVideoException(
                "No video initialized. Please call InitializeVideo() before attempting to retrieve metadata.");

        /// <summary>
        /// Retrieves metadata about the stream or initialized video, such as duration, frame rate, and resolution.
        /// </summary>
        /// <exception cref="YoloDotNetVideoException"></exception>
        public VideoMetadata GetVideoMetaData()
            => GetVideoService().VideoMetadata ?? throw new YoloDotNetVideoException(
                "No video initialized. Please call InitializeVideo() before attempting to retrieve metadata.");

        /// <summary>
        /// Starts decoding and processing video frames from the initialized video stream.
        /// </summary>
        public void StartVideoProcessing()
        {
            FFmpegService service;
            lock (_videoLock)
            {
                service = GetVideoService();
                if (_videoRunning) throw new InvalidOperationException("Video processing is already active.");
                _videoRunning = true;
            }
            try { service.Start(); }
            finally
            {
                lock (_videoLock) _videoRunning = false;
            }
        }

        /// <summary>
        /// Stops video frame processing and releases resources associated with the video stream.
        /// </summary>
        public void StopVideoProcessing()
            => GetVideoService().Stop();

        /// <summary>Gets the configured video service or throws a domain-specific initialization error.</summary>
        private FFmpegService GetVideoService()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            lock (_videoLock)
                return _ffmpegService ?? throw new YoloDotNetVideoException("No video initialized. Please call InitializeVideo() first.");
        }

        #endregion

        #region Model Info

        /// <summary>
        /// Gets a description of the currently loaded YOLO model,
        /// including the model type and version. Returns "No model loaded"
        /// if no model has been initialized.
        /// </summary>
        public string ModelInfo =>
            _detection.OnnxModel == null
                ? "No model loaded"
                : $"{_detection.OnnxModel.ModelType} (yolo {_detection.OnnxModel.ModelVersion.ToString().ToLower()})";

        #endregion

        #region Dispose

        /// <summary>Releases the processing module and any initialized video service.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            FFmpegService? video;
            lock (_videoLock)
            {
                video = _ffmpegService;
                _ffmpegService = null;
            }

            // 释放请求可来自当前帧回调本身。由视频服务在最后一个回调结束后交还模型。
            if (video is null) DisposeModel();
            else video.DisposeAfterRun(DisposeModel);
            GC.SuppressFinalize(this);
        }

        /// <summary>模型与执行提供程序仅释放一次，并保证异常时也回收原生会话。</summary>
        private void DisposeModel()
        {
            if (Interlocked.Exchange(ref _modelDisposed, 1) != 0) return;
            try { _detection.Dispose(); }
            finally { options.ExecutionProvider?.Dispose(); }
        }

        #endregion
    }
}
