using SkiaSharp;
using Snet.Core.handler;
using Snet.Model.data;
using Snet.Yolo.Server.handler;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.models.@enum;
using Snet.Yolo.Server.yolo.Extensions;
using Snet.Yolo.Server.yolo.Models;
using Snet.Yolo.Tool.Data;
using System.IO;

namespace Snet.Yolo.Tool.ViewModel;

public class YoloSegmentViewModel : YoloDetectViewModel
{
    /// <summary>
    /// 像素置信度
    /// </summary>
    public float PixelConfidence
    {
        get => pixelConfedence;
        set => SetProperty(ref pixelConfedence, value);
    }
    private float pixelConfedence = 0.65f;

    /// <summary>
    /// 验证图片
    /// </summary>
    public override async Task V_ImageAsync(ItemsControlBody item, CancellationToken token = default)
    {
        ResultImage = null;
        await Task.Run(async () =>
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(item.Path, token);
                using var image = SKImage.FromEncodedData(bytes) ?? throw new InvalidDataException(item.Path);
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                OperateResult operateResult = await RunIdentityAsync(OnnxType.Segmentation, new SegmentationData
                {
                    Confidence = Confidence,
                    Iou = Iou,
                    PixelConfidence = PixelConfidence,
                    File = bytes
                }, token);
                List<Segmentation> results = operateResult.GetSegmentationResult()?.ToSegmentation() ?? new List<Segmentation>();
                string msg = $"\r\n{App.LanguageOperate.GetLanguageValue("验证")} : {Path.GetFileName(item.Path)}\r\n{App.LanguageOperate.GetLanguageValue("大小")} : {item.Description}\r\n{App.LanguageOperate.GetLanguageValue("用时")} : {stopwatch.ElapsedMilliseconds} ms";
                msg += $"\r\n{App.LanguageOperate.GetLanguageValue("目标")} : <{results.Count}> {App.LanguageOperate.GetLanguageValue("个")}";
                if (results.Count > 0)
                {
                    for (int i = 0; i < results.Count; i++)
                    {
                        msg += $"\r\n<{i + 1}> {App.LanguageOperate.GetLanguageValue("标签")} : {results[i].Label.Name}";
                        msg += $"\r\n<{i + 1}> {App.LanguageOperate.GetLanguageValue("准度")} : {results[i].Confidence}";
                        msg += $"\r\n<{i + 1}> {App.LanguageOperate.GetLanguageValue("坐标")} : {results[i].BoundingBox.ToString()}";
                    }
                }
                msg += $"\r\n-------------------------------------------------------------------";
                using SKBitmap resultImage = image.Draw(results);   //绘制所有
                await PublishAsync(resultImage, results.Select(result => (double)result.Confidence), token);
                await msgShow(msg);
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                await msgShow($"{App.LanguageOperate.GetLanguageValue("验证图片异常")}:{ex.Message}");
            }
        }, token);
    }
}

