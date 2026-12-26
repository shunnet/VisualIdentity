using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Snet.Yolo.Server.models;
using Snet.Yolo.Tasks.Core.Config;
using Snet.Yolo.Tasks.Core.Editing;
using Snet.Yolo.Tasks.Core.History;
using Snet.Yolo.Tasks.Core.Models;
using Snet.Yolo.Tasks.Core.Serialization.Export;
using Snet.Yolo.Tasks.Core.Serialization.Import;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>以隔离任务和真实导出文件验证标注、类别与训练记录的关联。</summary>
public sealed class AnnotationIntegrityTests
{
    /// <summary>使用自定义图片字段验证导出端按配置读取原图。</summary>
    private const string Config = "<View><Image name='pic' value='$source'/><RectangleLabels name='box' toName='pic'><Label value='Part'/></RectangleLabels></View>";

    /// <summary>构造一条包含原图尺寸的矩形标注。</summary>
    private static ResultRow Rectangle(string label = "Part") => new()
    {
        FromName = "box", Type = RegionType.RectangleLabels, OriginalWidth = 640, OriginalHeight = 480,
        Value = new() { ["x"] = 20, ["y"] = 25, ["width"] = 10, ["height"] = 20, ["rectanglelabels"] = new JsonArray(label) },
    };

    /// <summary>创建本次自检独有的任务。</summary>
    private static AnnotationTask Sample(params ResultRow[] rows) => new()
    {
        Id = 7, Data = new() { ["source"] = "test.png" }, Annotations = [new() { Result = rows.ToList() }],
    };

    /// <summary>按 CSV/TSV 规则回读导出内容，检查任务列和同一控件的多个区域完整保留。</summary>
    [Theory]
    [InlineData(",")]
    [InlineData("\t")]
    public void Table_RoundTripsMultipleRegions(string separator)
    {
        var config = LabelingConfigParser.Parse(Config);
        var task = Sample(Rectangle(), Rectangle("A, B"));
        var table = separator == "," ? ExportService.Csv([task], config) : ExportService.Tsv([task], config);
        using var stream = new MemoryStream(Assert.Single(table.Files).Content);
        using var reader = new Microsoft.VisualBasic.FileIO.TextFieldParser(stream);
        reader.SetDelimiters(separator);
        var headers = reader.ReadFields()!;
        var fields = reader.ReadFields()!;
        Assert.Equal(headers.Length, fields.Length);
        Assert.Equal("7", fields[0]);
        Assert.Equal("box", headers[1]);
        var regions = JsonNode.Parse(fields[1])!.AsArray();
        Assert.Equal(2, regions.Count);
        Assert.Equal("Part", regions[0]!["rectanglelabels"]![0]!.ToString());
        Assert.Equal("A, B", regions[1]!["rectanglelabels"]![0]!.ToString());
    }

    /// <summary>尚未配置控件的任务也应正常导出任务编号。</summary>
    [Fact]
    public void Csv_EmptyConfig_ExportsTaskId()
    {
        var file = Assert.Single(ExportService.Csv([Sample()], new()).Files);
        Assert.Equal(["id", "7"], Encoding.UTF8.GetString(file.Content).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>仅修改大小写也要同步标签，并能从导出的 ZIP 中恢复同一类别和几何坐标。</summary>
    [Fact]
    public void CaseOnlyRename_PreservesBoxAndCustomImageInZip()
    {
        var task = Sample(Rectangle());
        var oldConfig = LabelingConfigParser.Parse(Config);
        var newConfig = LabelingConfigParser.Parse(Config.Replace("Part", "PART"));
        LabelSync.Apply([task], oldConfig, newConfig);
        Assert.True(ProjectLabelStatistics.HasLabel(task, "PART"));
        var png = PngEncoder.EncodeMask(new byte[640 * 480], 640, 480);
        var result = ExportService.YoloWithImages([task], newConfig, name => name == "test.png" ? png : null);
        using var stream = new MemoryStream(ZipHelper.Pack(result.Files));
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var plan = YoloWithImagesImporter.Inspect(zip, TestContext.Current.CancellationToken);
        Assert.Equal("PART", Assert.Single(plan.Classes));
        var box = Assert.Single(Assert.Single(plan.Images).Boxes);
        Assert.Equal(0, box.ClassIndex);
        Assert.Equal(0.25, box.XCenter);
        Assert.Equal(0.35, box.YCenter);
        Assert.Equal(0.1, box.Width);
        Assert.Equal(0.2, box.Height);
        using var saved = zip.GetEntry("images/1.png")!.Open();
        using var copy = new MemoryStream();
        saved.CopyTo(copy);
        Assert.Equal(png, copy.ToArray());
    }

    /// <summary>同一目录中只有一个标签文件时，不能把它同时分给同名不同后缀的图片。</summary>
    [Fact]
    public void Import_RejectsAmbiguousImagePair()
    {
        using var stream = new MemoryStream(ZipHelper.Pack([
            new("classes.txt", "0 Part"u8.ToArray()), new("images/1.jpg", [1]), new("images/1.png", [2]),
            new("labels/1.txt", "0 0.25 0.35 0.1 0.2"u8.ToArray())]));
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        Assert.Throws<InvalidDataException>(() => YoloWithImagesImporter.Inspect(zip, TestContext.Current.CancellationToken));
    }

    /// <summary>关键点冲突导致整个合并失败时，更早的行仍应保留原始名称。</summary>
    [Fact]
    public void FailedMerge_PreservesPriorRows()
    {
        var first = Sample(Rectangle());
        var pointA = new ResultRow { Type = RegionType.KeyPointLabels, ParentId = "box", Value = new() { ["keypointlabels"] = new JsonArray("a") } };
        var pointB = new ResultRow { Type = RegionType.KeyPointLabels, ParentId = "box", Value = new() { ["keypointlabels"] = new JsonArray("b") } };
        var names = new Dictionary<string, string> { ["Part"] = "New", ["a"] = "b" };
        Assert.Throws<InvalidDataException>(() => LabelSync.Apply([first, Sample(pointA, pointB)], names, new HashSet<string> { "New", "b" }));
        Assert.True(ProjectLabelStatistics.HasLabel(first, "Part"));
        Assert.Equal("a", pointA.Value["keypointlabels"]![0]!.ToString());
    }

    /// <summary>导出的图片尺寸要能解释像素框。</summary>
    [Fact]
    public void VocAndCoco_IncludeActualDimensions()
    {
        var config = LabelingConfigParser.Parse(Config);
        var task = Sample(Rectangle());
        var xml = XDocument.Parse(Encoding.UTF8.GetString(Assert.Single(ExportService.Voc([task], config).Files).Content));
        Assert.Equal("640", xml.Root!.Element("size")!.Element("width")!.Value);
        Assert.Equal("480", xml.Root!.Element("size")!.Element("height")!.Value);
        var image = JsonNode.Parse(Assert.Single(ExportService.Coco([task], config).Files).Content)!["images"]![0]!;
        Assert.Equal(640, image["width"]!.GetValue<int>());
        Assert.Equal(480, image["height"]!.GetValue<int>());
    }

    /// <summary>不同图片上的同名笔刷不得叠加，尺寸不同也要分别生成 PNG。</summary>
    [Fact]
    public void BrushPng_IsolatesMasksByImage()
    {
        static ResultRow Mask(int width) => new()
        {
            Type = RegionType.BrushLabels, OriginalWidth = width, OriginalHeight = 1,
            Value = new() { ["brushlabels"] = new JsonArray("Part"), ["rle"] = new JsonArray(width, 255) },
        };
        var result = ExportService.BrushPng([Sample(Mask(1)), Sample(Mask(2))], new());
        Assert.Equal(2, result.Files.Count);
        Assert.Equal(2, result.Files.Select(file => file.Path).Distinct().Count());
        Assert.All(result.Files, file => Assert.EndsWith("/Part.png", file.Path));
        Assert.Equal(PngEncoder.EncodeMask([255], 1, 1), result.Files[0].Content);
        Assert.Equal(PngEncoder.EncodeMask([255, 255], 2, 1), result.Files[1].Content);
    }

    /// <summary>文件名或工程不匹配的历史记录不得被列表或详情使用。</summary>
    [Fact]
    public async Task History_RejectsMismatchedRecords()
    {
        var root = Directory.CreateTempSubdirectory("history-integrity-");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new TrainingHistoryStore(root.FullName);
            var record = new TrainingRunRecord { Id = "run-a", ProjectId = "one", Kind = ProjectKind.Yolo };
            await store.SaveAsync("alice", record, token);
            var file = Path.Combine(store.ProjectDirectory(ProjectKind.Yolo, "alice", "one"), "history", "run-a.json");
            File.Move(file, Path.Combine(Path.GetDirectoryName(file)!, "run-b.json"));
            Assert.Empty(await store.ListAsync(ProjectKind.Yolo, "alice", "one", token));
            Assert.Null(await store.FindAsync(ProjectKind.Yolo, "alice", "one", "run-b", token));
            var destination = Path.Combine(store.ProjectDirectory(ProjectKind.Yolo, "alice", "two"), "history");
            Directory.CreateDirectory(destination);
            File.Copy(Path.Combine(Path.GetDirectoryName(file)!, "run-b.json"), Path.Combine(destination, "run-a.json"));
            Assert.Null(await store.FindAsync(ProjectKind.Yolo, "alice", "two", "run-a", token));
        }
        finally { root.Delete(recursive: true); }
    }
}
