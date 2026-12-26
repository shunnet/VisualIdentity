using System.Globalization;
using Snet.Yolo.Tasks.Core.Training;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>验证命令行与 CSV 输出不受宿主语言或数值显示方式影响。</summary>
public sealed class TrainingInputParsingTests
{
    /// <summary>查询未指定 nounits 时，NVIDIA 在表头和每行显存值后附加单位。</summary>
    [Theory]
    [InlineData("name, compute_cap, driver_version, memory.total [MiB]\nRTX, 8.9, 555.23, 16376 MiB")]
    [InlineData("name, driver_version, memory.total [MiB]\nRTX, 555.23, 16376 MiB")]
    public void ReadMemoryWithColumnUnit(string output)
        => Assert.Equal(16376, Assert.Single(NvidiaSmiParser.ParseCsv(output)).MemoryMb);

    /// <summary>使用逗号小数点的区域设置不能把 Turing 的 7.5 错认成 75。</summary>
    [Theory]
    [InlineData("de-DE", "7.5")]
    [InlineData("fr-FR", "7.5")]
    [InlineData("en-US", "7,5")]
    public void ChooseChannelIndependentlyOfHostCulture(string culture, string capability)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var gpu = new GpuInfo("RTX", capability, "555.23", null, null);
            Assert.Equal(7.5, gpu.ComputeCapParsed);
            Assert.Equal("cu118", CudaMapping.Select(CudaMapping.TryParse(capability), gpu.DriverVersion, OsKind.Windows));
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    /// <summary>未知算力按未知设备处理，不应匹配新架构。</summary>
    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void IgnoreNonFiniteComputeCapability(string capability)
        => Assert.Null(CudaMapping.TryParse(capability));

    /// <summary>损失最后一列的小数尾数不应被当作完整值，验证指标也支持指数格式。</summary>
    [Fact]
    public void ReadScientificNotationWithoutTruncatingExponent()
    {
        var progress = YoloOutputParser.Parse("3/10 1.2G 0.2 0.1 1.23e-05 2 640: 100%");
        Assert.Equal(1.23e-05, progress?.DflLoss);
        var metrics = YoloOutputParser.ParseMetrics("all 12 18 1E-5 2.34e-04 0.3 0.1");
        Assert.Equal(1e-5, metrics?.Precision);
        Assert.Equal(2.34e-04, metrics?.Recall);
    }

    /// <summary>浮点上溢不能污染可序列化的实时指标。</summary>
    [Fact]
    public void IgnoreOverflowedLoss()
        => Assert.Null(YoloOutputParser.Parse("3/10 1.2G 0.2 0.1 1e999 2 640: 100%")?.DflLoss);
}
