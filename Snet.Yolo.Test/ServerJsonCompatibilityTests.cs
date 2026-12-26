using Snet.Yolo.Server.anomalib;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>验证裁剪安全的 JSON 元数据保留各类文件原有的读取规则与缺省值。</summary>
public sealed class ServerJsonCompatibilityTests
{
    /// <summary>旧版一致性报告未提供分数差时，不能按零误差放行。</summary>
    [Fact]
    public void ParityReport_MissingDifference_KeepsFailClosedDefault()
    {
        var report = AnomalibParityResult.Parse("""
            {"status":"passed","sampleCount":1,"normalSampleCount":1,"minimumMaskIou":1}
            """);

        Assert.True(double.IsPositiveInfinity(report.MaxScoreDifference));
        Assert.Empty(report.SampleResults);
        Assert.Empty(report.Errors);
        Assert.False(report.CanRegister);
    }

    /// <summary>一致性报告继续拒绝字段名大小写错误及未知字段。</summary>
    [Theory]
    [InlineData("""{"Status":"passed"}""")]
    [InlineData("""{"status":"passed","extra":1}""")]
    public void ParityReport_InvalidFieldName_IsRejected(string json)
    {
        Assert.Throws<InvalidDataException>(() => AnomalibParityResult.Parse(json));
    }

    /// <summary>训练指标允许扩展字段和不同大小写，旧文件缺失的集合仍可直接枚举。</summary>
    [Fact]
    public void TrainingMetrics_LegacyAndExtendedFields_AreAccepted()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"GPUNAME":"sample","CompletedEpochs":8,"extra":{"future":true}}""");
            var metrics = Assert.IsType<AnomalibRunMetricsFile>(AnomalibRunMetricsFile.TryRead(path));
            Assert.Equal("sample", metrics.GpuName);
            Assert.Equal(8, metrics.CompletedEpochs);
            Assert.Empty(metrics.Epochs);
            Assert.Empty(metrics.TimingsSeconds);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
