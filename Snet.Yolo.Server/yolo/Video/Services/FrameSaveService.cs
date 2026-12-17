// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (c) 2025 Niklas Swärd
// https://github.com/NickSwardh/YoloDotNet

using SkiaSharp;
using Snet.Yolo.Server.yolo.Exceptions;
using System.Collections.Concurrent;
namespace Snet.Yolo.Server.yolo.Video.Services
{
    internal static class FrameSaveService
    {
        // 每次启动独占一条有界队列。关闭后旧消费者不会取走新一代的帧。
        private static BlockingCollection<(byte[] frameBytes, string fileName)>? _frameQueue;
        private static Task _backgroundTask = Task.CompletedTask;
        private static readonly object _lifecycleLock = new();
        private static Exception? _lastError;
        private static bool _isRunning;

        /// <summary>
        /// Add SKBitmap to queue
        /// </summary>
        /// <param name="image"></param>
        /// <param name="fileName"></param>
        /// <param name="format"></param>
        /// <param name="quality"></param>
        public static void AddToQueue(SKBitmap image,
            string fileName,
            SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg,
            int quality = 100)
        {
            using var memoryStream = new MemoryStream();

            image.Encode(memoryStream, format, quality);
            byte[] encodedBytes = memoryStream.ToArray();

            Enqueue(encodedBytes, fileName);
        }

        /// <summary>
        /// Add SKImage to queue
        /// </summary>
        /// <param name="image"></param>
        /// <param name="fileName"></param>
        /// <param name="format"></param>
        /// <param name="quality"></param>
        public static void AddToQueue(SKImage image,
            string fileName,
            SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg,
            int quality = 100)
        {
            using var memoryStream = new MemoryStream();

            using var imageData = image.Encode(format, quality);
            imageData.SaveTo(memoryStream);

            byte[] encodedBytes = memoryStream.ToArray();

            Enqueue(encodedBytes, fileName);
        }

        /// <summary>显式启动或在首张图片入队时启动；不让预取消的任务跳过清理逻辑。</summary>
        public static void Start()
        {
            lock (_lifecycleLock)
            {
                if (_isRunning) return;
                var queue = new BlockingCollection<(byte[] frameBytes, string fileName)>(100);
                _lastError = null;
                _frameQueue = queue;
                _isRunning = true;
                _backgroundTask = Task.Run(() => ProcessQueue(queue));
            }
        }

        /// <summary>停止接收新帧，给已接受的写入留出完成时间。等待期间不占用生命周期锁。</summary>
        private static void Stop()
        {
            Task worker;
            lock (_lifecycleLock)
            {
                if (!_isRunning) return;
                _frameQueue!.CompleteAdding();
                worker = _backgroundTask;
            }

            if (!worker.Wait(TimeSpan.FromSeconds(5)))
            {
                lock (_lifecycleLock)
                    if (ReferenceEquals(worker, _backgroundTask) && _isRunning)
                        _lastError = new TimeoutException("Timed out while stopping the frame-save worker.");
            }
        }

        /// <summary>消费线程负责唯一一次释放队列，并将写盘失败报告给后续调用方。</summary>
        private static void ProcessQueue(BlockingCollection<(byte[] frameBytes, string fileName)> queue)
        {
            Exception? failure = null;
            try
            {
                foreach (var (imageBytes, fileName) in queue.GetConsumingEnumerable())
                    WriteFrameToFile(fileName, imageBytes);
            }
            catch (Exception error) { failure = error; }
            finally
            {
                lock (_lifecycleLock)
                {
                    _lastError = failure;
                    _isRunning = false;
                    _frameQueue = null;
                    queue.Dispose();
                }
            }
        }

        /// <summary>入队与关闭互斥，满载时限制等待，避免推理线程无限阻塞。</summary>
        private static void Enqueue(byte[] encodedBytes, string fileName)
        {
            lock (_lifecycleLock)
            {
                if (_lastError is not null)
                    throw new YoloDotNetException("The frame-save worker stopped after an I/O failure.", _lastError);
                if (!_isRunning) Start();
                if (_frameQueue!.IsAddingCompleted)
                    throw new InvalidOperationException("The frame-save service is stopping.");
                if (!_frameQueue.TryAdd((encodedBytes, fileName), millisecondsTimeout: 100))
                    throw new YoloDotNetException("The frame-save queue is full.");
            }
        }

        /// <summary>Writes one encoded frame and truncates any previous file contents.</summary>
        internal static void WriteFrameToFile(string fileName, ReadOnlySpan<byte> imageBytes)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

            using var fileStream = new FileStream(
                fileName,
                FileMode.Create,
                FileAccess.Write,
                FileShare.Read,
                4096,
                FileOptions.SequentialScan);

            fileStream.Write(imageBytes);
        }

        /// <summary>停止当前批次。下一次入队将创建独立的新批次。</summary>
        public static void DisposeStaticFrameQueue()
        {
            Stop();
        }
    }
}
