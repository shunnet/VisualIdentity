using CommunityToolkit.Mvvm.Input;
using SkiaSharp;
using Snet.Core.handler;
using Snet.Model.data;
using Snet.Utility;
using Snet.Windows.Controls.handler;
using Snet.Windows.Core.mvvm;
using Snet.Yolo.Server.handler;
using Snet.Yolo.Server.@interface;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.models.@enum;
using Snet.Yolo.Server.yolo.Extensions;
using Snet.Yolo.Server.yolo.Models;
using Snet.Yolo.Tool.Data;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Snet.Yolo.Tool.ViewModel;

public class YoloDetectViewModel : BindNotify, IDisposable
{
    private int _disposed;

    /// <summary>固定本次识别的硬件与会话，完成后归还使用权；下次识别读取已应用的新配置。</summary>
    /// <param name="onnxType">当前验证页对应的模型任务类型。</param>
    /// <param name="data">图片及当前任务的识别参数。</param>
    /// <param name="token">本次识别的取消令牌。</param>
    /// <returns>包含结构化结果和运行耗时的识别结果。</returns>
    protected async Task<OperateResult> RunIdentityAsync(OnnxType onnxType, IData data, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        token.ThrowIfCancellationRequested();
        using var lease = App.Runtime.Acquire(OnnxModel, onnxType);
        var result = await (data switch
        {
            ClassificationData input => lease.Operate.RunAsync(input, token),
            ObbDetectionData input => lease.Operate.RunAsync(input, token),
            ObjectDetectionData input => lease.Operate.RunAsync(input, token),
            PoseEstimationData input => lease.Operate.RunAsync(input, token),
            SegmentationData input => lease.Operate.RunAsync(input, token),
            _ => throw new ArgumentException("不支持的 YOLO 识别参数类型。", nameof(data)),
        }).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!result.Status) { throw new InvalidOperationException(result.Message); }
        return result;
    }

    public Visibility ImagesVisibility
    {
        get => _ImagesVisibility;
        set => SetProperty(ref _ImagesVisibility, value);
    }
    private Visibility _ImagesVisibility = Visibility.Collapsed;

    /// <summary>
    /// 结果image
    /// </summary>
    public ImageSource? ResultImage
    {
        get => GetProperty(() => ResultImage);
        set => SetProperty(() => ResultImage, value);
    }

    /// <summary>
    /// 置信度阈值
    /// </summary>
    public float Confidence
    {
        get => _Confidence;
        set => SetProperty(ref _Confidence, value);
    }
    private float _Confidence = 0.2f;

    /// <summary>
    /// 交并比阈值
    /// </summary>
    public float Iou
    {
        get => _Iou;
        set => SetProperty(ref _Iou, value);
    }
    private float _Iou = 0.7f;

    /// <summary>
    /// 模型路径
    /// </summary>
    public string OnnxModel
    {
        get => GetProperty(() => OnnxModel);
        set
        {
            SetProperty(() => OnnxModel, value);
        }
    }

    /// <summary>
    /// 源路径
    /// </summary>
    public string SourcePath
    {
        get => GetProperty(() => SourcePath);
        set => SetProperty(() => SourcePath, value);
    }


    private readonly object _tokenLock = new();
    private CancellationTokenSource? tokenSource;

    /// <summary>每个页签同一时间只允许加载目录或运行一项验证，防止命令交叉更新同一结果。</summary>
    public bool CanStart => tokenSource is null && Volatile.Read(ref _disposed) == 0;

    /// <summary>切换命令可用状态，停止请求发出后仍等待当前任务退出。</summary>
    private void UpdateCommands()
    {
        OnPropertyChanged(nameof(CanStart));
        p_VA_Image?.NotifyCanExecuteChanged();
        p_VS_Image?.NotifyCanExecuteChanged();
        p_XV_Image?.NotifyCanExecuteChanged();
        p_SV_Image?.NotifyCanExecuteChanged();
        p_V_Image_Stop?.NotifyCanExecuteChanged();
    }

    /// <summary>任务拥有并最终释放令牌源，停止命令及窗口关闭只负责请求取消。</summary>
    private async Task RunExclusiveAsync(Func<CancellationToken, Task> execute)
    {
        using var source = new CancellationTokenSource();
        lock (_tokenLock)
        {
            if (!CanStart) { return; }
            tokenSource = source;
        }
        try
        {
            UpdateCommands();
            await execute(source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            lock (_tokenLock) { tokenSource = null; }
            UpdateCommands();
        }
    }

    /// <summary>停止目录扫描或当前验证。重复点击不会重复取消。</summary>
    public IAsyncRelayCommand V_Image_Stop => p_V_Image_Stop ??= new AsyncRelayCommand(V_Image_StopAsync,
        () => tokenSource is { IsCancellationRequested: false });
    private IAsyncRelayCommand? p_V_Image_Stop;
    private async Task V_Image_StopAsync()
    {
        lock (_tokenLock)
        {
            if (tokenSource is not { IsCancellationRequested: false }) { return; }
            tokenSource.Cancel();
        }
        await msgShow(App.LanguageOperate.GetLanguageValue("验证已停止") ?? string.Empty);
    }

    /// <summary>
    /// 模型路径选择命令
    /// </summary>
    public IAsyncRelayCommand OnnxModelSelect => p_OnnxModelSelect ??= new AsyncRelayCommand(OnnxModelSelectAsync);
    IAsyncRelayCommand? p_OnnxModelSelect;
    private Task OnnxModelSelectAsync()
    {
        string path = Win32Handler.Select(App.LanguageOperate.GetLanguageValue("请选择模型路径") ?? string.Empty, false, new Dictionary<string, string> { ["onnx"] = "*.onnx" });
        if (!path.IsNullOrWhiteSpace())
        {
            OnnxModel = path;
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// 源路径选择命令
    /// </summary>
    public IAsyncRelayCommand SourcePathSelect => p_SourcePathSelect ??= new AsyncRelayCommand(SourcePathSelectAsync);
    IAsyncRelayCommand? p_SourcePathSelect;
    private async Task SourcePathSelectAsync()
    {
        string path = Win32Handler.Select(App.LanguageOperate.GetLanguageValue("请选择需要验证图片的文件夹") ?? string.Empty, true);
        if (!string.IsNullOrWhiteSpace(path)) { await LoadSourceAsync(path); }
    }

    /// <summary>切换目录时清除上一批结果。后台按文件读取头信息，不为每张大图解码完整像素。</summary>
    internal Task LoadSourceAsync(string path) => RunExclusiveAsync(async token =>
    {
        var dispatcher = Application.Current.Dispatcher;
        SourcePath = path;
        ResultImage = null;
        ImagesVisibility = Visibility.Collapsed;
        ItemsControlSource.Clear();
        try
        {
            await Task.Run(async () =>
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp" };
                foreach (var file in Directory.EnumerateFiles(path, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (!extensions.Contains(Path.GetExtension(file))) { continue; }
                    try
                    {
                        using var stream = File.OpenRead(file);
                        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException(Path.GetFileName(file));
                        var item = new ItemsControlBody
                        {
                            Name = Path.GetFileNameWithoutExtension(file),
                            Description = $"{codec.Info.Width} x {codec.Info.Height} ({stream.Length.GetFileSize()})",
                            Path = file
                        };
                        await dispatcher.InvokeAsync(() =>
                        {
                            if (token.IsCancellationRequested) { return; }
                            ItemsControlSource.Add(item);
                            ImagesVisibility = Visibility.Visible;
                        });
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await msgShow($"{App.LanguageOperate.GetLanguageValue("读取失败")}: {file}，{ex.Message}");
                    }
                }
            }, token);
            token.ThrowIfCancellationRequested();
            await msgShow(ItemsControlSource.Count > 0
                ? $"{App.LanguageOperate.GetLanguageValue("已加载")}{ItemsControlSource.Count}{App.LanguageOperate.GetLanguageValue("张原图")}"
                : App.LanguageOperate.GetLanguageValue("未检索到图片") ?? string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await msgShow($"{App.LanguageOperate.GetLanguageValue("读取失败")}: {path}，{ex.Message}");
        }
    });

    /// <summary>
    /// 消息
    /// </summary>
    public string Message
    {
        get => GetProperty(() => Message);
        set => SetProperty(() => Message, value);
    }
    public IAsyncRelayCommand MessageClear => p_MessageClear ??= new AsyncRelayCommand<string>(MessageClearAsync);
    IAsyncRelayCommand? p_MessageClear;
    private Task MessageClearAsync(string? e)
    {
        Message = string.Empty;
        return Task.CompletedTask;
    }

    /// <summary>
    /// 信息框事件
    /// </summary>
    public IAsyncRelayCommand MessageTextChanged => p_MessageTextChanged ??= new AsyncRelayCommand<TextChangedEventArgs>(MessageTextChangedAsync);
    IAsyncRelayCommand? p_MessageTextChanged;
    /// <summary>
    /// 信息框事件
    /// 让滚动条一直处在最下方
    /// </summary>
    public Task MessageTextChangedAsync(TextChangedEventArgs? e)
    {
        if (e?.Source is not TextBox textBox) { return Task.CompletedTask; }
        textBox.SelectionStart = textBox.Text.Length;
        textBox.SelectionLength = 0;
        textBox.ScrollToEnd();
        return Task.CompletedTask;
    }
    /// <summary>
    /// 消息显示
    /// </summary>
    /// <param name="msg">消息</param>
    /// <returns></returns>
    public async Task msgShow(string msg, bool isDateTime = true)
    {
        if (msg.IsNullOrWhiteSpace())
            return;
        if (Application.Current == null)
            return;
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (Message?.Length > 10000)
            {
                Message = string.Empty;
            }
            if (isDateTime)
            {
                Message += $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.ffffff")} : {msg}\r\n";
            }
            else
            {
                Message += $"{msg}\r\n";
            }
        });
    }

    /// <summary>
    /// 项控件源数据
    /// </summary>
    public ObservableCollection<ItemsControlBody> ItemsControlSource
    {
        get => _ItemsControlSource;
        set => SetProperty(ref _ItemsControlSource, value);
    }
    private ObservableCollection<ItemsControlBody> _ItemsControlSource = new ObservableCollection<ItemsControlBody>();


    /// <summary>
    /// 验证所有图片
    /// </summary>
    public IAsyncRelayCommand VA_Image => p_VA_Image ??= new AsyncRelayCommand(VA_ImageAsync, () => CanStart);
    private IAsyncRelayCommand? p_VA_Image;
    /// <summary>使用稳定快照线性遍历图片。停止后不再更新剩余图片的选中状态。</summary>
    public Task VA_ImageAsync() => RunExclusiveAsync(async token =>
    {
        var items = ItemsControlSource.ToArray();
        foreach (var item in items) { item.IsSelected = false; }
        ItemsControlBody? previous = null;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (previous is not null) { previous.IsSelected = false; }
            item.IsSelected = true;
            previous = item;
            await V_ImageAsync(item, token);
        }
    });

    /// <summary>验证点击命令时已勾选的图片。</summary>
    public IAsyncRelayCommand VS_Image => p_VS_Image ??= new AsyncRelayCommand(VS_ImageAsync, () => CanStart);
    private IAsyncRelayCommand? p_VS_Image;
    public Task VS_ImageAsync() => RunExclusiveAsync(async token =>
    {
        foreach (var item in ItemsControlSource.Where(item => item.IsSelected).ToArray())
        {
            token.ThrowIfCancellationRequested();
            await V_ImageAsync(item, token);
        }
    });

    /// <summary>验证下一张，到末尾后回到第一张。</summary>
    public IAsyncRelayCommand XV_Image => p_XV_Image ??= new AsyncRelayCommand(XV_ImageAsync, () => CanStart);
    private IAsyncRelayCommand? p_XV_Image;
    public Task XV_ImageAsync() => RunExclusiveAsync(token => MoveAsync(1, token));

    /// <summary>验证上一张，第一张之前为最后一张。</summary>
    public IAsyncRelayCommand SV_Image => p_SV_Image ??= new AsyncRelayCommand(SV_ImageAsync, () => CanStart);
    private IAsyncRelayCommand? p_SV_Image;
    public Task SV_ImageAsync() => RunExclusiveAsync(token => MoveAsync(-1, token));

    /// <summary>无选中项时从第一张开始，否则按方向循环定位。</summary>
    private async Task MoveAsync(int offset, CancellationToken token)
    {
        var count = ItemsControlSource.Count;
        if (count == 0) { return; }
        var selected = ItemsControlSource.FirstOrDefault(item => item.IsSelected);
        var index = selected is null ? 0 : (ItemsControlSource.IndexOf(selected) + offset + count) % count;
        foreach (var item in ItemsControlSource) { item.IsSelected = false; }
        var current = ItemsControlSource[index];
        current.IsSelected = true;
        await V_ImageAsync(current, token);
    }

    /// <summary>仅在有效任务完成时，在界面线程一起发布图片与统计数据。</summary>
    protected async Task PublishAsync(SKBitmap image, IEnumerable<double> scores, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bitmap = await ConvertSKImageToImageSourceAsync(image);
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            ResultImage = bitmap;
            if (Statistics) { Confidences.AddRange(scores); }
        });
    }

    /// <summary>
    /// 验证图片
    /// </summary>
    public virtual async Task V_ImageAsync(ItemsControlBody item, CancellationToken token = default)
    {
        ResultImage = null;
        await Task.Run(async () =>
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(item.Path, token);
                using var image = SKImage.FromEncodedData(bytes) ?? throw new InvalidDataException(item.Path);
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                OperateResult operateResult = await RunIdentityAsync(OnnxType.ObjectDetection, new ObjectDetectionData
                {
                    Confidence = Confidence,
                    Iou = Iou,
                    File = bytes
                }, token);
                List<ObjectDetection> results = operateResult.GetObjectDetectionResult()?.ToObjectDetection() ?? new List<ObjectDetection>();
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
                using SKBitmap resultImage = image.Draw(results);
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

    /// <summary>
    /// 转换图片
    /// </summary>
    public async Task<ImageSource> ConvertSKImageToImageSourceAsync(SKBitmap skImage, SKEncodedImageFormat sK = SKEncodedImageFormat.Png)
    {
        return await Task.Run(() =>
        {
            using (var data = skImage.Encode(sK, 100))
            using (var ms = new MemoryStream(data.ToArray()))
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad; // 避免文件锁
                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze(); // 可用于跨线程场景
                return bitmap;
            }
        });
    }


    /// <summary>
    /// 统计状态
    /// </summary>
    public bool Statistics
    {
        get => statistics;
        set => SetProperty(ref statistics, value);
    }
    private bool statistics = false;

    public List<double> Confidences
    {
        get => confidences;
        set => SetProperty(ref confidences, value);
    }
    private List<double> confidences = new List<double>();

    public IAsyncRelayCommand Start => p_Start ??= new AsyncRelayCommand(StartAsync);
    IAsyncRelayCommand? p_Start;
    private async Task StartAsync()
    {
        if (Statistics)
        {
            await msgShow("统计已启动!!!");
            return;
        }
        await msgShow("开始统计");
        Confidences.Clear();
        Statistics = true;
    }


    public IAsyncRelayCommand Stop => p_Stop ??= new AsyncRelayCommand(StopAsync);
    IAsyncRelayCommand? p_Stop;
    private async Task StopAsync()
    {
        if (!Statistics)
        {
            await msgShow("统计未启动!!!");
            return;
        }
        if (Confidences.Count > 0)
        {
            double average = Confidences.Average();
            string msg = $"共检测到{Confidences.Count}个目标，平均置信度为：{average}";
            await msgShow("\r\n" + msg);
            await Snet.Windows.Controls.message.MessageBox.Show(msg, "提示");
        }
        else
        {
            await msgShow("平均值计算失败");
        }
        Statistics = false;
    }




    /// <summary>
    /// 右键复制
    /// </summary>
    public IAsyncRelayCommand MenuItemCopyClick => p_MenuItemCopyClick ??= new AsyncRelayCommand<object?>(OnMenuItemCopyClickAsync);
    IAsyncRelayCommand? p_MenuItemCopyClick;
    /// <summary>
    /// 右键复制 被点击
    /// </summary>
    public async Task OnMenuItemCopyClickAsync(object? e)
    {
        if (ResultImage is BitmapSource bitmap)
        {
            CopyImageToClipboard(bitmap);
            await Windows.Controls.message.MessageBox.Show("结果图已复制到粘贴板", "提示", Windows.Controls.@enum.MessageBoxButton.OK, Windows.Controls.@enum.MessageBoxImage.Information);
        }
    }


    public static void CopyImageToClipboard(ImageSource imageSource)
    {
        if (imageSource is BitmapSource bitmapSource)
        {
            Clipboard.SetImage(bitmapSource);
        }
        else
        {
            throw new InvalidOperationException("ImageSource 不是 BitmapSource，无法复制。");
        }
    }

    /// <summary>
    /// 停止视图持有的验证任务；会话由应用级运行服务按活动使用权释放。
    /// </summary>
    public void DisposeResources()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
        lock (_tokenLock)
        {
            tokenSource?.Cancel();
        }
    }

    /// <summary>释放视图模型持有的推理会话和取消令牌。</summary>
    public void Dispose() => DisposeResources();
}
