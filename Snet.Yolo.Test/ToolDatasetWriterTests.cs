using Snet.Yolo.Tool.Services;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>桌面数据统一导出仅用临时目录验证类别顺序、坐标精度及失败隔离。</summary>
public sealed class ToolDatasetWriterTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("snet-dataset-").FullName;

    /// <summary>两种常见目录布局、同名源文件和含制表符的标注均应保留正确对应关系。</summary>
    [Fact]
    public void Export_PreservesSourceCoordinatesAndReindexesClasses()
    {
        const string coordinates = "\t0.012300 0.32 0.02 0.19";
        var first = CreateSample("A", "images/train", "labels/train", "7" + coordinates);
        var second = CreateSample("B", "val/images", "val/labels", "9" + coordinates);
        var output = Path.Combine(_root, "output");
        ToolDatasetWriter.Export(output, "images", "labels", [("wood", first), ("plastic", second)]);

        Assert.Equal("7" + coordinates, File.ReadAllText(Path.Combine(first, "labels/train/1.txt")));
        Assert.Equal("9" + coordinates, File.ReadAllText(Path.Combine(second, "val/labels/1.txt")));
        Assert.Equal("0" + coordinates, File.ReadAllLines(Path.Combine(output, "labels/0_1.txt")).Single());
        Assert.Equal("1" + coordinates, File.ReadAllLines(Path.Combine(output, "labels/1_1.txt")).Single());
        Assert.Equal("A", File.ReadAllText(Path.Combine(output, "images/0_1.JPG")));
        Assert.Equal("B", File.ReadAllText(Path.Combine(output, "images/1_1.JPG")));
        var config = File.ReadAllLines(Path.Combine(output, "config.yaml"));
        Assert.Equal("  0: \"wood\"", config[^2]);
        Assert.Equal("  1: \"plastic\"", config[^1]);
    }

    /// <summary>后续类别中存在非法标注时不能留下半成品，已存在的用户配置不得被覆盖。</summary>
    [Fact]
    public void Export_FailureDoesNotPublishPartialDatasetOrOverwriteExistingConfiguration()
    {
        var first = CreateSample("A", "images", "labels", "2 0.1 0.2 0.01 0.04");
        var second = CreateSample("B", "images", "labels", "broken");
        var output = Path.Combine(_root, "output");
        Assert.Throws<InvalidDataException>(() => ToolDatasetWriter.Export(output, "images", "labels", [("a", first), ("b", second)]));
        Assert.Empty(Directory.EnumerateFileSystemEntries(output));
        var file = Path.Combine(output, "config.yaml");
        File.WriteAllText(file, "original");
        Assert.Throws<IOException>(() => ToolDatasetWriter.Export(output, "images", "labels", [("a", first)]));
        Assert.Equal("original", File.ReadAllText(file));
    }

    /// <summary>非法输出子目录或位于输入内的目标不得触发文件复制。</summary>
    [Fact]
    public void Export_RejectsNestedDestinationAndInvalidFolder()
    {
        var first = CreateSample("A", "images", "labels", "2 0.1 0.2 0.01 0.04");
        var nested = Path.Combine(first, "new");
        Assert.Throws<IOException>(() => ToolDatasetWriter.Export(nested, "images", "labels", [("a", first)]));
        Assert.Throws<ArgumentException>(() => ToolDatasetWriter.Export(nested, "..", "labels", [("a", first)]));
        Assert.False(Directory.Exists(nested));
    }

    /// <summary>测试只复制图片文件，不依赖解码器。文件内容标识源目录，便于核验映射。</summary>
    private string CreateSample(string name, string images, string labels, string row)
    {
        var input = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(input, images));
        Directory.CreateDirectory(Path.Combine(input, labels));
        File.WriteAllText(Path.Combine(input, images, "1.JPG"), name);
        File.WriteAllText(Path.Combine(input, labels, "1.txt"), row);
        return input;
    }

    /// <summary>只删除本用例创建的临时数据集。</summary>
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
