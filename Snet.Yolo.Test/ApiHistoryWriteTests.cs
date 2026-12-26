using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Snet.Yolo.Api.Services;
using Snet.Yolo.Server;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Api.Handler;
using Snet.Yolo.Api.Model;
using Snet.Yolo.Server.models.@enum;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>历史图像的三文件提交只能清理本次创建的文件，保留冲突前的用户数据。</summary>
public sealed class ApiHistoryWriteTests : IDisposable
{
    /// <summary>每个用例独占一个临时根目录。</summary>
    private readonly string _root = Directory.CreateTempSubdirectory("snet-api-history-").FullName;

    /// <summary>模拟历史原图重名，结果图已提交时也不能覆盖、删除旧图或留下半套结果。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Collision_PreservesOriginalAndRollsBackOwnFiles(bool asynchronous)
    {
        var config = new ConfigModel { BasePath = _root, OriginalImageNamingFormat = "existing.jpeg" };
        var type = OnnxType.ObjectDetection;
        var directory = Directory.CreateDirectory(Path.Combine(_root, DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), type.ToString()));
        var original = Path.Combine(directory.FullName, config.OriginalImageNamingFormat);
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(original, "preserve", token);
        if (asynchronous)
        {
            await Assert.ThrowsAsync<IOException>(() => ImageHandler.SaveImageAsync([1], [2], new { Label = "test" }, type, config, token));
        }
        else
        {
            Assert.Throws<IOException>(() => ImageHandler.SaveImage([1], [2], new { Label = "test" }, type, config));
        }
        Assert.Equal(original, Assert.Single(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)));
        Assert.Equal("preserve", await File.ReadAllTextAsync(original, token));
    }

    /// <summary>并发写入使用独立文件名，三个文件始终属于同一识别请求。</summary>
    [Fact]
    public async Task ConcurrentWrites_PublishCompleteSets()
    {
        var config = new ConfigModel { BasePath = _root, NameFormat = "'batch'" };
        var token = TestContext.Current.CancellationToken;
        var names = await Task.WhenAll(Enumerable.Range(1, 8).Select(index =>
            ImageHandler.SaveImageAsync([(byte)index], [(byte)(index + 10)], new { Index = index }, OnnxType.ObjectDetection, config, token)));
        Assert.Equal(names.Length, names.Distinct().Count());
        var files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories);
        Assert.Equal(3 * names.Length, files.Length);
        for (var i = 0; i < names.Length; i++)
        {
            string Find(string format) => Assert.Single(files, path => Path.GetFileName(path) == string.Format(format, names[i]));
            Assert.Equal(i + 1, Assert.Single(await File.ReadAllBytesAsync(Find(config.ResultImageNamingFormat), token)));
            Assert.Equal(i + 11, Assert.Single(await File.ReadAllBytesAsync(Find(config.OriginalImageNamingFormat), token)));
            using var details = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Find(config.DetailsNamingFormat), token));
            Assert.Equal(i + 1, details.RootElement.GetProperty("Index").GetInt32());
        }
    }


    /// <summary>真实 CPU 推理未命中目标时，完整绘制接口仍应返回有效空集合与两张可下载图片。</summary>
    [Theory]
    [InlineData("0.999", 0)]
    [InlineData("0.5", 2)]
    public async Task Draw_ReturnsDetectionsAndImagesEvenWithoutHits(string threshold, int count)
    {
        var token = TestContext.Current.CancellationToken;
        await using var factory = new ApiRuntimeApplicationFactory();
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<OnnxRuntimeService>().Configure(new(), token);
        var config = factory.Services.GetRequiredService<IOptions<ConfigModel>>().Value;
        config.BasePath = Path.Combine(_root, "history");
        var models = factory.Services.GetRequiredService<ManageOperate>();
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".onnx");
        // 原始张量测试模型返回 0..9。将两个候选的固定分数调整到有效范围，分别验证有命中、无命中。
        var model = ExecutionProviderFixtures.Float;
        var scores = model.AsSpan().IndexOf(new byte[] { 0, 0, 0, 65, 0, 0, 16, 65 });
        Assert.True(scores > 0);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(model.AsSpan(scores), 0.8f);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(model.AsSpan(scores + 4), 0.9f);
        await File.WriteAllBytesAsync(path, model, token);
        var index = 0;
        try
        {
            Assert.True((await models.AddAsync("snet", path, "api-no-hits", OnnxType.ObjectDetection, token)).Status);
            var own = await models.QueryByOwnerAsync("snet", token);
            Assert.True(own.GetDetails(out List<OnnxData>? rows));
            index = Assert.Single(rows!, row => row.name == Path.GetFileName(path)).index;
            using var bitmap = new SKBitmap(4, 4);
            bitmap.Erase(SKColors.Gray);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 90);
            using var body = new MultipartFormDataContent();
            body.Add(new StringContent(index.ToString(System.Globalization.CultureInfo.InvariantCulture)), "onnxIndex");
            body.Add(new StringContent("{\"Confidence\":" + threshold + "}"), "paramJson");
            body.Add(new ByteArrayContent(encoded.ToArray()), "file", "input.png");
            using var response = await client.PostAsync("/api/yolo/IdentityDraw", body, token);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(token);
            using var document = System.Text.Json.JsonDocument.Parse(json);
            Assert.True(document.RootElement.GetProperty("Status").GetBoolean(), json);
            var result = document.RootElement.GetProperty("ResultData");
            Assert.Equal(count, result.GetProperty("Result").GetArrayLength());
            foreach (var property in new[] { "OriginalImage", "MarkImage" })
            {
                var url = new Uri(result.GetProperty(property).GetString()!);
                using var image = SKBitmap.Decode(await client.GetByteArrayAsync(url.PathAndQuery, token));
                Assert.Equal(4, image.Width);
                Assert.Equal(4, image.Height);
            }
        }
        finally
        {
            if (index > 0) { await models.DeleteAsync("snet", index, false, CancellationToken.None); }
        }
    }

    /// <summary>清理测试的独立临时目录。</summary>
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
