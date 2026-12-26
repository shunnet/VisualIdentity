using CommunityToolkit.Mvvm.Input;
using MaterialDesignThemes.Wpf;
using Snet.Core.handler;
using Snet.Utility;
using Snet.Windows.Controls.handler;
using Snet.Windows.Controls.message;
using Snet.Windows.Controls.property;
using Snet.Windows.Core.handler;
using Snet.Windows.Core.mvvm;
using Snet.Yolo.Tool.Data;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Snet.Yolo.Tool.Services;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Snet.Yolo.Tool.ViewModel;

public class YoloDataUnificationViewModel : BindNotify
{

    /// <summary>
    /// 缓存参数对话框
    /// </summary>
    public static readonly PropertyControl param = InjectionWpf.GetService<PropertyControl>();

    public ObservableCollection<NamesModel> DataGridItemsSource
    {
        get => _DataGridItemsSource;
        set => SetProperty(ref _DataGridItemsSource, value);
    }
    private ObservableCollection<NamesModel> _DataGridItemsSource = new ObservableCollection<NamesModel>();

    /// <summary>
    /// 插件选中
    /// </summary>
    public NamesModel? DataGridSelectedItem
    {
        get => GetProperty(() => DataGridSelectedItem);
        set => SetProperty(() => DataGridSelectedItem, value);
    }


    /// <summary>
    /// 存储路径
    /// </summary>
    public string SavePath
    {
        get => GetProperty(() => SavePath);
        set => SetProperty(() => SavePath, value);
    }
    public IAsyncRelayCommand SelectSavePath => selectSavePath ??= new AsyncRelayCommand(SelectSavePathAsync);
    private IAsyncRelayCommand? selectSavePath;
    private async Task SelectSavePathAsync()
    {
        var path = Win32Handler.Select("请选择文件夹".GetLanguageValue() ?? string.Empty, true);
        if (!string.IsNullOrWhiteSpace(path)) { SavePath = path; }
    }


    /// <summary>
    /// 内容菜单打开触发
    /// </summary>
    public IAsyncRelayCommand DataGrid_ContextMenuOpening => dataGrid_ContextMenuOpening ??= new AsyncRelayCommand<ContextMenuEventArgs>(DataGrid_ContextMenuOpeningAsync);
    private IAsyncRelayCommand? dataGrid_ContextMenuOpening;
    private async Task DataGrid_ContextMenuOpeningAsync(ContextMenuEventArgs? e)
    {
        if (e?.Source is not DataGrid dataGrid)
            return;

        // 最终裁决：
        // 只要当前不是“行右键”，就禁止弹出
        //if (dataGrid.SelectedItem == null)
        //{
        //    e.Handled = true;
        //}
    }

    /// <summary>
    /// 鼠标右键点击触发
    /// </summary>
    public IAsyncRelayCommand DataGrid_PreviewMouseRightButtonDown => dataGrid_PreviewMouseRightButtonDown ??= new AsyncRelayCommand<MouseButtonEventArgs>(DataGrid_PreviewMouseRightButtonDownAsync);
    private IAsyncRelayCommand? dataGrid_PreviewMouseRightButtonDown;
    private async Task DataGrid_PreviewMouseRightButtonDownAsync(MouseButtonEventArgs? e)
    {
        if (e?.Source is not DataGrid dataGrid)
            return;

        System.Windows.DependencyObject dep = (System.Windows.DependencyObject)e.OriginalSource;

        while (dep != null && dep is not DataGridRow)
            dep = VisualTreeHelper.GetParent(dep);

        if (dep is DataGridRow row)
        {
            // 右键在行上
            dataGrid.SelectedItem = row.Item;
            row.IsSelected = true;
            row.Focus();
        }
        else
        {
            // 右键空白：清空选择
            dataGrid.SelectedItem = null;
            e.Handled = true; // 阻止默认右键
        }
    }


    public IAsyncRelayCommand AddItem => addItem ??= new AsyncRelayCommand(AddItemAsync);
    private IAsyncRelayCommand? addItem;
    private async Task AddItemAsync()
    {
        NamesModel names = new NamesModel();
        names.Index = DataGridItemsSource.Count;
        param.SetBasics(names);
        if ((await DialogHost.Show(param, "DialogHost"))?.ToBool() == true)
        {
            var model = param.GetBasics().GetSource<NamesModel>();
            if (model is not null && !model.IsNull())
            {
                DataGridItemsSource.Add(model);
            }
        }
    }


    public IAsyncRelayCommand UpdateItem => updateItem ??= new AsyncRelayCommand(UpdateItemAsync);
    private IAsyncRelayCommand? updateItem;
    private async Task UpdateItemAsync()
    {
        if (DataGridSelectedItem is null) { return; }
        NamesModel? names = DataGridSelectedItem.DeepCopy();
        if (names is null) { return; }
        param.SetBasics(names);
        if ((await DialogHost.Show(param, "DialogHost"))?.ToBool() == true)
        {
            var model = param.GetBasics().GetSource<NamesModel>();
            if (model is not null && !model.IsNull())
            {
                DataGridSelectedItem.Name = model.Name;
                DataGridSelectedItem.Describe = model.Describe;
            }
        }
    }


    public IAsyncRelayCommand RemoveItem => removeItem ??= new AsyncRelayCommand(RemoveItemAsync);
    private IAsyncRelayCommand? removeItem;
    private async Task RemoveItemAsync()
    {
        if (DataGridSelectedItem is null) { return; }
        DataGridItemsSource.Remove(DataGridSelectedItem);
        int index = 0;
        foreach (var item in DataGridItemsSource)
        {
            item.Index = index;
            index++;
        }
    }



    public IAsyncRelayCommand Handle => handle ??= new AsyncRelayCommand(HandleAsync);
    private IAsyncRelayCommand? handle;
    private async Task HandleAsync()
    {
        if (SavePath.IsNullOrWhiteSpace())
        {
            await MessageBox.Show("存储路径为空".GetLanguageValue(App.LanguageOperate) ?? "存储路径为空", "提示".GetLanguageValue(App.LanguageOperate) ?? "提示", Windows.Controls.@enum.MessageBoxButton.OK, Windows.Controls.@enum.MessageBoxImage.Error);
            return;
        }

        if (DataGridItemsSource.Count == 0) { return; }

        // 只在 UI 线程读取一次可编辑状态，后台按本次快照复制和转换，避免长时间阻塞窗口。
        var output = SavePath;
        var images = ImageFolderName;
        var labels = LabelFolderName;
        var sources = DataGridItemsSource.Select(item => (item.Name, item.Path)).ToArray();
        try
        {
            await Task.Run(() => ToolDatasetWriter.Export(output, images, labels, sources));
        }
        catch (Exception ex)
        {
            await MessageBox.Show(("处理异常：".GetLanguageValue(App.LanguageOperate) ?? "处理异常：") + ex.Message, "提示".GetLanguageValue(App.LanguageOperate) ?? "提示", Windows.Controls.@enum.MessageBoxButton.OK, Windows.Controls.@enum.MessageBoxImage.Error);
            return;
        }
        await MessageBox.Show("处理完成".GetLanguageValue(App.LanguageOperate) ?? "处理完成", "提示".GetLanguageValue(App.LanguageOperate) ?? "提示", Windows.Controls.@enum.MessageBoxButton.OK, Windows.Controls.@enum.MessageBoxImage.Information);
        OpenFolder(output);
    }

    public string ImageFolderName
    {
        get => imageFolderName;
        set => SetProperty(ref imageFolderName, value);
    }
    private string imageFolderName = "images";


    public string LabelFolderName
    {
        get => labelFolderName;
        set => SetProperty(ref labelFolderName, value);
    }
    private string labelFolderName = "labels";

    /// <summary>
    /// 在指定根目录下，递归查找所有指定名称的文件夹，
    /// 并收集这些文件夹中的指定类型文件
    /// </summary>
    /// <param name="rootPath">根目录</param>
    /// <param name="targetFolderName">目标文件夹名称（如 images、labels 等）</param>
    /// <param name="extensions">
    /// 允许的文件扩展名（如 ".jpg", ".txt"），
    /// 传 null 或空集合表示不限制类型
    /// </param>
    /// <returns>符合条件的文件完整路径集合</returns>
    public List<string> CollectFiles(
        string rootPath,
        string targetFolderName,
        IEnumerable<string>? extensions = null) => ToolDatasetWriter.CollectFiles(rootPath, targetFolderName, extensions);

    /// <summary>替换输出副本上的类别编号，保持其余坐标精度。</summary>
    public static void ReplaceClassId(string labelFilePath, int newClassId) => ToolDatasetWriter.ReplaceClassId(labelFilePath, newClassId);

    /// <summary>写入类别配置，不覆盖目标目录的已有配置。</summary>
    public void CreateConfigYaml(string savePath, string imagePathName, IDictionary<int, string> names)
    {
        Directory.CreateDirectory(savePath);
        ToolDatasetWriter.WriteConfig(Path.Combine(savePath, "config.yaml"), savePath, imagePathName, names);
    }

    public void OpenFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return;

        if (!Directory.Exists(folderPath))
            return;

        Process.Start(new ProcessStartInfo
        {
            FileName = folderPath,
            UseShellExecute = true
        });
    }
}
