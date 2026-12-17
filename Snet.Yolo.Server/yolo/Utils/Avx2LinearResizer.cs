// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2025 Niklas Swärd
// https://github.com/NickSwardh/YoloDotNet

using SkiaSharp;
using Snet.Yolo.Server.yolo.Exceptions;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
namespace Snet.Yolo.Server.yolo.Utils
{
    /// <summary>
    /// Resize a Gray8 image using bilinear interpolation with AVX2 acceleration.
    /// Source and destination must be Gray8 format.
    /// 
    /// The method relies heavily on SIMD (Single Instruction, Multiple Data)
    /// for processing multiple pixels at once, using a single instruction.
    /// 
    /// Uses AVX2 (Advanced Vector Extensions 2) that gives the CPU the ability
    /// to do 256-bit wide SIMD math — super fast math on multiple values at once.
    /// </summary>
    public static unsafe class Avx2LinearResizer
    {
        /// <summary>Resizes a Gray8 bitmap into a preallocated Gray8 destination bitmap.</summary>
        /// <param name="src">The source bitmap.</param>
        /// <param name="dst">The destination bitmap.</param>
        public static void ScalePixels(SKBitmap src, SKBitmap dst)
        {
            if (src.ColorType != SKColorType.Gray8 || dst.ColorType != SKColorType.Gray8)
                throw new YoloDotNetException("Both source and destination bitmaps must be Gray8 format.");

            if (!Avx2.IsSupported)
                throw new PlatformNotSupportedException("AVX2 is required.");

            int srcW = src.Width;
            int srcH = src.Height;
            int dstW = dst.Width;
            int dstH = dst.Height;

            Span<byte> srcSpan = src.GetPixelSpan();
            Span<byte> dstSpan = dst.GetPixelSpan();

            int srcStride = src.RowBytes;
            int dstStride = dst.RowBytes;

            float scaleX = (float)srcW / dstW;
            float scaleY = (float)srcH / dstH;

            // Precompute horizontal mapping
            int[] x0s = new int[dstW];
            int[] x1s = new int[dstW];
            float[] wxs = new float[dstW];

            for (int dx = 0; dx < dstW; dx++)
            {
                float sx = dx * scaleX;
                int x0 = (int)sx;
                int x1 = Math.Min(x0 + 1, srcW - 1);
                x0s[dx] = x0;
                x1s[dx] = x1;
                wxs[dx] = sx - x0;
            }

            fixed (byte* pSrc = srcSpan)
            fixed (byte* pDst = dstSpan)
            fixed (int* px0s = x0s)
            fixed (int* px1s = x1s)
            fixed (float* pwxs = wxs)
            {
                for (int dy = 0; dy < dstH; dy++)
                {
                    float sy = dy * scaleY;
                    int y0 = (int)sy;
                    int y1 = Math.Min(y0 + 1, srcH - 1);
                    float wy = sy - y0;

                    int srcRow0 = y0 * srcStride;
                    int srcRow1 = y1 * srcStride;
                    int dstRow = dy * dstStride;

                    var wyVec = Vector256.Create(wy);

                    int dx = 0;
                    while (dx + 32 <= dstW)
                    {
                        // Check if x0 and x1 are contiguous for this 32-pixel block
                        if (IsContiguous(px0s + dx, 32) && IsContiguous(px1s + dx, 32))
                        {
                            // SIMD path
                            byte* topLeft = pSrc + srcRow0 + px0s[dx];
                            byte* topRight = pSrc + srcRow0 + px1s[dx];
                            byte* bottomLeft = pSrc + srcRow1 + px0s[dx];
                            byte* bottomRight = pSrc + srcRow1 + px1s[dx];

                            // 每次只扩展 8 个灰度值，直接在寄存器内完成横向、纵向插值。
                            // 不在内层循环分配向量数组，也不跨越行尾读取。
                            for (int i = 0; i < 32; i += 8)
                            {
                                var wx = Avx.LoadVector256(pwxs + dx + i);
                                var top = Interpolate(Expand(topLeft + i), Expand(topRight + i), wx);
                                var bottom = Interpolate(Expand(bottomLeft + i), Expand(bottomRight + i), wx);
                                Store8FloatsToBytes(Interpolate(top, bottom, wyVec), pDst + dstRow + dx + i);
                            }

                            dx += 32;
                        }
                        else
                        {
                            // Non-contiguous: fallback to scalar
                            for (int i = 0; i < 32; i++)
                            {
                                int px = dx + i;
                                int x0 = px0s[px];
                                int x1 = px1s[px];
                                float wx = pwxs[px];

                                byte p00 = pSrc[srcRow0 + x0];
                                byte p10 = pSrc[srcRow0 + x1];
                                byte p01 = pSrc[srcRow1 + x0];
                                byte p11 = pSrc[srcRow1 + x1];

                                float iTop = p00 + (p10 - p00) * wx;
                                float iBottom = p01 + (p11 - p01) * wx;
                                float iValue = iTop + (iBottom - iTop) * wy;

                                pDst[dstRow + px] = (byte)(iValue + 0.5f);
                            }
                            dx += 32;
                        }
                    }

                    // Remaining pixels
                    for (; dx < dstW; dx++)
                    {
                        int x0 = px0s[dx];
                        int x1 = px1s[dx];
                        float wx = pwxs[dx];

                        byte p00 = pSrc[srcRow0 + x0];
                        byte p10 = pSrc[srcRow0 + x1];
                        byte p01 = pSrc[srcRow1 + x0];
                        byte p11 = pSrc[srcRow1 + x1];

                        float iTop = p00 + (p10 - p00) * wx;
                        float iBottom = p01 + (p11 - p01) * wx;
                        float iValue = iTop + (iBottom - iTop) * wy;

                        pDst[dstRow + dx] = (byte)(iValue + 0.5f);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsContiguous(int* ptr, int length)
        {
            for (int i = 1; i < length; i++)
                if (ptr[i] != ptr[i - 1] + 1)
                    return false;
            return true;
        }

        /// <summary>将连续八个无符号灰度字节扩展为浮点通道。</summary>
        private static Vector256<float> Expand(byte* pixels)
            => Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(pixels));

        /// <summary>沿单轴线性插值，保留无 FMA 指令机器的计算路径。</summary>
        private static Vector256<float> Interpolate(Vector256<float> left, Vector256<float> right, Vector256<float> weight)
        {
            var delta = Avx.Subtract(right, left);
            return Fma.IsSupported ? Fma.MultiplyAdd(delta, weight, left) : Avx.Add(left, Avx.Multiply(delta, weight));
        }

        private static void Store8FloatsToBytes(Vector256<float> vec, byte* dst)
        {
            var rounded = Avx.Add(vec, Vector256.Create(0.5f));
            var intVec = Avx.ConvertToVector256Int32WithTruncation(rounded);

            Vector128<int> lower = intVec.GetLower();
            Vector128<int> upper = intVec.GetUpper();

            Vector128<short> packed16 = Sse2.PackSignedSaturate(lower, upper);
            Vector128<byte> packed8 = Sse2.PackUnsignedSaturate(packed16, packed16);

            for (int i = 0; i < 8; i++)
                dst[i] = packed8.GetElement(i);
        }
    }
}
