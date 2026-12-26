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

public class YoloPoseViewModel : YoloDetectViewModel
{
    FallDetector fallDetector = new FallDetector();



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

                OperateResult operateResult = await RunIdentityAsync(OnnxType.PoseEstimation, new PoseEstimationData
                {
                    Confidence = Confidence,
                    Iou = Iou,
                    File = bytes
                }, token);
                List<PoseEstimation> results = operateResult.GetPoseEstimationResult()?.ToPoseEstimation() ?? new List<PoseEstimation>();
                List<PoseEstimation> newResults = new List<PoseEstimation>();
                string msg = $"\r\n{App.LanguageOperate.GetLanguageValue("验证")} : {Path.GetFileName(item.Path)}\r\n{App.LanguageOperate.GetLanguageValue("大小")} : {item.Description}\r\n{App.LanguageOperate.GetLanguageValue("用时")} : {stopwatch.ElapsedMilliseconds} ms";
                msg += $"\r\n{App.LanguageOperate.GetLanguageValue("目标")} : <{results.Count}> {App.LanguageOperate.GetLanguageValue("个")}";
                if (results.Count > 0)
                {
                    for (int i = 0; i < results.Count; i++)
                    {
                        msg += $"\r\n<{i + 1}> {App.LanguageOperate.GetLanguageValue("标签")} : {results[i].Label.Name}";
                        msg += $"\r\n<{i + 1}> {App.LanguageOperate.GetLanguageValue("准度")} : {results[i].Confidence}";
                        msg += $"\r\n<{i + 1}> {App.LanguageOperate.GetLanguageValue("坐标")} : {results[i].BoundingBox.ToString()}";
                        bool fall = fallDetector.IsPersonFallen(FallDetector.ToBodyModelList(results[i].KeyPoints), image.Height);
                        msg += $"\r\n<{i + 1}> 状态 : {(fall ? "跌倒" : "未跌倒")}";
                        if (fall)
                        {
                            newResults.Add(results[i]);
                        }
                    }
                }
                msg += $"\r\n-------------------------------------------------------------------";
                using SKBitmap resultImage = image.Draw(results, new PoseDrawingOptions { KeyPointMarkers = new PoseEstimationCustomKeyPointColorHandler().GetKeyPoints(), PoseConfidence = Confidence, BorderThickness = 3 });   //绘制所有
                //using SKBitmap resultImage = image.Draw(newResults, new PoseDrawingOptions { KeyPointMarkers = CustomKeyPointColorMap.KeyPoints, PoseConfidence = Confidence });  //只绘制跌倒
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
