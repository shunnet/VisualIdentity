using Snet.Yolo.Server.inference;
using Snet.Yolo.Server.yolo.Enums;
using Snet.Yolo.Server.yolo.Exceptions;
using Snet.Yolo.Server.yolo.Extensions;
using Snet.Yolo.Server.yolo.Models;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>验证 ONNX 原生会话和兼容元数据入口的解析、隔离及错误处理。</summary>
public sealed class OnnxSessionMetadataTests
{
    /// <summary>通过执行提供程序的 object 接口读取真实张量，修改快照后重新解析应独立计算标签与输入长度。</summary>
    [Theory]
    [InlineData(ModelDataType.Float)]
    [InlineData(ModelDataType.Float16)]
    public void ParseOnnx_SeparatesRuntimeAndSnapshotMetadata(ModelDataType dataType)
    {
        using var provider = new CpuExecutionProvider(
            dataType == ModelDataType.Float ? ExecutionProviderFixtures.Float : ExecutionProviderFixtures.Half);
        var source = provider.Session.ParseOnnx();
        Assert.Equal(dataType, source.ModelDataType);
        Assert.Equal(ModelType.ObjectDetection, source.ModelType);
        Assert.Equal(48, source.InputShapeSize);

        source.InputShapes["images"][2] = 3;
        source.OutputShapes["output0"][1] = 6;
        source.CustomMetaData["names"] = "{0: 'new'}";
        var copy = source.ParseOnnx();
        Assert.Equal(36, copy.InputShapeSize);
        Assert.Equal("new", Assert.Single(copy.Labels).Name);
        Assert.NotSame(source.InputShapes["images"], copy.InputShapes["images"]);
        Assert.NotSame(source.OutputShapes["output0"], copy.OutputShapes["output0"]);
        Assert.NotSame(source.CustomMetaData, copy.CustomMetaData);

        var fresh = provider.Session.ParseOnnx();
        Assert.Equal(new long[] { 1, 3, 4, 4 }, fresh.InputShapes["images"]);
        Assert.Equal(new[] { 1, 5, 2 }, fresh.OutputShapes["output0"]);
        Assert.Equal("part", Assert.Single(fresh.Labels).Name);
    }

    /// <summary>未声明输入、输入数量错误或缺少必要模型字段时应返回模型校验错误。</summary>
    [Fact]
    public void ParseOnnx_RejectsIncompleteAndAmbiguousMetadata()
    {
        Assert.Throws<YoloDotNetModelException>(() => new OnnxModel().ParseOnnx());
        var source = new OnnxModel
        {
            InputShapes = new() { ["images"] = [1, 3, 4, 4], ["extra"] = [1] },
            OutputShapes = new() { ["output0"] = [1, 5, 2] }
        };
        var multiple = Assert.Throws<YoloDotNetModelException>(() => source.ParseOnnx());
        Assert.Contains("exactly one image input", multiple.Message);

        source.InputShapes.Remove("extra");
        var missing = Assert.Throws<YoloDotNetModelException>(() => source.ParseOnnx());
        Assert.Contains("task", missing.Message);
    }
}
