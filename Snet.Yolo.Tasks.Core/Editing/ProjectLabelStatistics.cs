namespace Snet.Yolo.Tasks.Core.Editing;

using Snet.Yolo.Tasks.Core.Models;

/// <summary>汇总项目中各标签的实际标注区域数。</summary>
public static class ProjectLabelStatistics
{
    /// <summary>读取各结果行类型对应的标签字段，并兼容旧数据使用的通用字段。</summary>
    public static Dictionary<string, int> Count(IEnumerable<AnnotationTask> tasks)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            foreach (var annotation in task.Annotations.Where(item => item.WasCancelled != true))
            {
                foreach (var row in annotation.Result)
                {
                    var (_, names) = ReadLabels(row);
                    foreach (var name in names) { counts[name] = counts.GetValueOrDefault(name) + 1; }
                }
            }
        }
        return counts;
    }

    /// <summary>判断任务的有效标注中是否包含指定类别。</summary>
    public static bool HasLabel(AnnotationTask task, string label)
        => task.Annotations.Any(annotation => annotation.WasCancelled != true &&
            annotation.Result.Any(row => ReadLabels(row).Names.Contains(label, StringComparer.Ordinal)));

    /// <summary>返回真实存储字段及其标签，兼容旧数据的通用字段。</summary>
    internal static (string Field, List<string> Names) ReadLabels(ResultRow row)
    {
        if (row.Value is null) { return (row.Type, []); }
        var field = row.Type;
        var names = field switch
        {
            RegionType.RectangleLabels or RegionType.PolygonLabels or RegionType.KeyPointLabels
                or RegionType.EllipseLabels or RegionType.BrushLabels or RegionType.Labels or RegionType.Choices
                => ValueAccess.GetStringList(row.Value, field),
            _ => [],
        };
        if (names.Count == 0 && field != RegionType.Labels)
        {
            names = ValueAccess.GetStringList(row.Value, RegionType.Labels);
            if (names.Count > 0) { return (RegionType.Labels, names); }
        }
        return names.Count == 0 && field != RegionType.Choices
            ? (RegionType.Choices, ValueAccess.GetStringList(row.Value, RegionType.Choices))
            : (field, names);
    }
}
