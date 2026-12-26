using SkiaSharp;
using Snet.Utility;
using Snet.Yolo.Api.Model;
using Snet.Yolo.Server.models.@enum;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Snet.Yolo.Api.Handler
{
    /// <summary>
    /// 图片处理
    /// </summary>
    public static class ImageHandler
    {
        /// <summary>单张图片允许的最大解码像素数，防止小体积压缩炸弹耗尽内存。</summary>
        public const long MaximumDecodedPixels = 100_000_000;

        /// <summary>
        /// 获取图片字节数组
        /// </summary>
        /// <param name="file">表单文件对象</param>
        /// <param name="token">取消令牌</param>
        /// <returns>字节数据</returns>
        public static async Task<byte[]> GetBytesAsync(this IFormFile file, CancellationToken token = default)
        {
            if (file.Length is < 0 or > int.MaxValue) { throw new InvalidDataException("文件过大，无法载入内存。"); }
            var bytes = new byte[(int)file.Length];
            await using var stream = file.OpenReadStream();
            await stream.ReadExactlyAsync(bytes, token);
            return bytes;
        }

        /// <summary>验证上传内容确实是可解码图片，且解码尺寸位于安全上限内。</summary>
        /// <param name="bytes">上传图片的完整编码字节。</param>
        /// <returns>校验成功时返回 true。</returns>
        public static bool ValidateEncodedImage(byte[] bytes)
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null) { return false; }
            var info = codec.Info;
            return info.Width > 0 && info.Height > 0 && (long)info.Width * info.Height <= MaximumDecodedPixels;
        }


        /// <summary>
        /// 获取后缀名
        /// </summary>
        /// <param name="file">表单文件对象</param>
        /// <param name="containsSymbols">是否包含符号</param>
        /// <returns>后缀名</returns>
        public static string GetSuffix(this IFormFile file, bool containsSymbols = false)
        {
            string extension = Path.GetExtension(file.FileName);
            if (containsSymbols)
            {
                return extension;
            }
            return extension.TrimStart('.');
        }

        /// <summary>
        /// 获取图片字节
        /// </summary>
        /// <param name="sKBitmap">源</param>
        /// <param name="contentType">内容类型</param>
        /// <returns>图片字节</returns>
        public static byte[] GetImageByte(this SKBitmap sKBitmap, out string contentType)
        {
            using var resultImage = SKImage.FromBitmap(sKBitmap);
            using var encoded = resultImage.Encode(SKEncodedImageFormat.Jpeg, 100);
            contentType = "image/jpeg";
            return encoded.ToArray();
        }

        /// <summary>将上传图片转码为 JPEG，使存储内容与配置的 <c>.jpeg</c> 文件名及 MIME 类型一致。</summary>
        /// <param name="image">已解码的源图片。</param>
        /// <returns>JPEG 编码后的字节数据。</returns>
        public static byte[] ToJpegBytes(this SKImage image)
        {
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 100);
            return encoded.ToArray();
        }

        /// <summary>
        /// 公共复用的 JsonSerializerOptions，避免每次 new（减少 GC 与开销）
        /// </summary>
        private static readonly JsonSerializerOptions _jsonOptions = new JsonSerializerOptions
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true
        };

        /// <summary>同步保存三件套。所有写入先落至临时文件，再按同一规则发布。</summary>
        /// <typeparam name="T">可序列化的识别结果。</typeparam>
        /// <param name="result">标注图。</param>
        /// <param name="origina">原图。</param>
        /// <param name="data">识别详情。</param>
        /// <param name="type">任务类型。</param>
        /// <param name="configModel">历史记录存储配置。</param>
        /// <returns>历史记录名称。</returns>
        public static string SaveImage<T>(byte[] result, byte[] origina, T data, OnnxType type, ConfigModel configModel)
        {
            var (name, files) = PrepareFiles(type, configModel, uniqueSuffix: false);
            try
            {
                File.WriteAllBytes(files[0].Temporary, result);
                File.WriteAllBytes(files[1].Temporary, origina);
                File.WriteAllText(files[2].Temporary, data.ToJson(_jsonOptions));
                Publish(files);
                return name;
            }
            catch { CleanupTemporary(files); throw; }
        }

        /// <summary>并行暂存图片与详情。所有写入完成且请求未取消时才发布记录。</summary>
        /// <typeparam name="T">可序列化的识别结果。</typeparam>
        /// <param name="result">标注图。</param>
        /// <param name="origina">原图。</param>
        /// <param name="data">识别详情。</param>
        /// <param name="type">任务类型。</param>
        /// <param name="configModel">历史记录存储配置。</param>
        /// <param name="cancellationToken">取消文件写入的令牌。</param>
        /// <returns>包含并发防重后缀的历史记录名称。</returns>
        public static async Task<string> SaveImageAsync<T>(byte[] result, byte[] origina, T data, OnnxType type, ConfigModel configModel, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (name, files) = PrepareFiles(type, configModel, uniqueSuffix: true);
            try
            {
                var json = data.ToJson(_jsonOptions);
                await Task.WhenAll(
                    File.WriteAllBytesAsync(files[0].Temporary, result, cancellationToken),
                    File.WriteAllBytesAsync(files[1].Temporary, origina, cancellationToken),
                    File.WriteAllTextAsync(files[2].Temporary, json, cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                Publish(files);
                return name;
            }
            catch { CleanupTemporary(files); throw; }
        }

        /// <summary>读写和定期清理统一使用公历日期。文件名不能脱离当前任务的历史目录。</summary>
        private static (string Name, (string Temporary, string Target)[] Files) PrepareFiles(OnnxType type, ConfigModel config, bool uniqueSuffix)
        {
            var now = DateTime.Now;
            var date = now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var name = now.ToString(config.NameFormat) + (uniqueSuffix ? "-" + Guid.NewGuid().ToString("N")[..8] : "");
            var directory = Path.Combine(config.BasePath, date, type.ToString());
            var suffix = ".tmp-" + Guid.NewGuid().ToString("N");

            (string Temporary, string Target) Resolve(string format)
            {
                var file = string.Format(format, name);
                if (string.IsNullOrWhiteSpace(file) || file is "." or ".." || file != Path.GetFileName(file))
                    throw new InvalidDataException("历史记录命名格式必须生成单个文件名。");
                var target = Path.Combine(directory, file);
                return (target + suffix, target);
            }

            var files = new[] { Resolve(config.ResultImageNamingFormat), Resolve(config.OriginalImageNamingFormat), Resolve(config.DetailsNamingFormat) };
            if (files.Select(file => file.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
                throw new InvalidDataException("标注图、原图与详情的文件名不能重复。");
            Directory.CreateDirectory(directory);
            return (name, files);
        }

        /// <summary>详情最后发布。重名或移动失败时只回滚本次成功移动的文件，绝不删除冲突目标。</summary>
        private static void Publish((string Temporary, string Target)[] files)
        {
            var committed = 0;
            try
            {
                foreach (var file in files)
                {
                    File.Move(file.Temporary, file.Target);
                    committed++;
                }
            }
            catch
            {
                for (var i = 0; i < committed; i++) { TryDelete(files[i].Target); }
                throw;
            }
        }

        /// <summary>仅清理本次请求的暂存文件。</summary>
        private static void CleanupTemporary((string Temporary, string Target)[] files)
        {
            foreach (var file in files) { TryDelete(file.Temporary); }
        }

        /// <summary>回滚失败不应掩盖导致提交失败的原始异常。</summary>
        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
