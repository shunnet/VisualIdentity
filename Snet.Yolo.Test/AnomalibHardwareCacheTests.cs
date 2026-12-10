using SkiaSharp;
using Snet.Yolo.Server.inference;
using Snet.Yolo.Server.anomalib;
using System.Security.Cryptography;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>设备切换必须替换缓存会话，同时尊重旧会话的活动租约。</summary>
public sealed class AnomalibHardwareCacheTests
{
    private const string Model = "CAg6uAMKMRIKcHJlZF9zY29yZSIIQ29uc3RhbnQqGQoFdmFsdWUqDQgBEAEiBM3MzD1CAXOgAQQKLhIKcHJlZF9sYWJlbCIIQ29uc3RhbnQqFgoFdmFsdWUqCggBEAkqAQBCAWygAQQKchILYW5vbWFseV9tYXAiCENvbnN0YW50KlkKBXZhbHVlKk0IAQgECAQQASJAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEIBbaABBApAEglwcmVkX21hc2siCENvbnN0YW50KikKBXZhbHVlKh0IAQgECAQQCSoQAAAAAAAAAAAAAAAAAAAAAEIBcKABBBIEdGVzdFofCgVpbnB1dBIWChQIARIQCgIIAQoCCAMKAgggCgIIIGIYCgpwcmVkX3Njb3JlEgoKCAgBEgQKAggBYhgKCnByZWRfbGFiZWwSCgoICAkSBAoCCAFiIQoLYW5vbWFseV9tYXASEgoQCAESDAoCCAEKAggECgIIBGIfCglwcmVkX21hc2sSEgoQCAkSDAoCCAEKAggECgIIBEIECgAQDQ==";

    /// <summary>同设备复用一次会话，配置标识变化后必须创建新的原生会话。</summary>
    [Fact]
    public async Task ChangedDevice_ReplacesCachedSession()
    {
        var files = CreateFixture();
        try
        {
            var factory = new SwitchingAnomalibOptionsFactory();
            using var inference = new AnomalibOnnxInference(factory);
            await inference.IdentifyAsync(files.Model, files.Manifest, files.Image, TestContext.Current.CancellationToken);
            await inference.IdentifyAsync(files.Model, files.Manifest, files.Image, TestContext.Current.CancellationToken);
            Assert.Equal(1, factory.Created);
            factory.CacheKey = "device-b";
            await inference.IdentifyAsync(files.Model, files.Manifest, files.Image, TestContext.Current.CancellationToken);
            Assert.Equal(2, factory.Created);
        }
        finally { Directory.Delete(files.Directory, true); }
    }

    /// <summary>删除模型必须等待当前设备和切换前设备的所有活动租约。</summary>
    [Fact]
    public async Task ReleaseAsync_WaitsForRetiredAndCurrentDeviceLeases()
    {
        var files = CreateFixture();
        try
        {
            var factory = new SwitchingAnomalibOptionsFactory();
            using var inference = new AnomalibOnnxInference(factory);
            using var first = inference.Acquire(files.Model, files.Manifest);
            factory.CacheKey = "device-b";
            using var second = inference.Acquire(files.Model, files.Manifest);
            Assert.Equal(2, factory.Created);
            var release = inference.ReleaseAsync(files.Model, TestContext.Current.CancellationToken);
            Assert.False(release.IsCompleted);
            second.Dispose();
            Assert.False(release.IsCompleted);
            first.Dispose();
            await release.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally { Directory.Delete(files.Directory, true); }
    }

    /// <summary>API 硬件切换清空缓存后可继续识别，原活动租约不会被提前释放。</summary>
    [Fact]
    public async Task Clear_RetiresActiveSessionsAndAllowsNewInference()
    {
        var files = CreateFixture();
        try
        {
            var factory = new SwitchingAnomalibOptionsFactory();
            using var inference = new AnomalibOnnxInference(factory);
            using var active = inference.Acquire(files.Model, files.Manifest);
            inference.Clear();
            await inference.IdentifyAsync(files.Model, files.Manifest, files.Image, TestContext.Current.CancellationToken);
            Assert.Equal(2, factory.Created);
            active.Dispose();
            await inference.IdentifyAsync(files.Model, files.Manifest, files.Image, TestContext.Current.CancellationToken);
            Assert.Equal(2, factory.Created);
        }
        finally { Directory.Delete(files.Directory, true); }
    }

    /// <summary>活动租约及刚归还的会话不能过期；空闲超时后重新获取时加载新会话。</summary>
    [Fact]
    public void IdleExpiration_WaitsUntilLastLeaseHasBeenIdleForTheFullTimeout()
    {
        var files = CreateFixture();
        try
        {
            var clock = new ManualClock();
            var factory = new SwitchingAnomalibOptionsFactory();
            using var inference = new AnomalibOnnxInference(factory, clock);
            using (var active = inference.Acquire(files.Model, files.Manifest))
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                inference.ExpireIdleSessions();
                using var same = inference.Acquire(files.Model, files.Manifest);
                Assert.Same(active.Session, same.Session);
            }
            clock.Advance(TimeSpan.FromSeconds(19));
            inference.ExpireIdleSessions();
            Assert.Equal(1, factory.Created);
            clock.Advance(TimeSpan.FromSeconds(2));
            inference.ExpireIdleSessions();
            using var next = inference.Acquire(files.Model, files.Manifest);
            Assert.Equal(2, factory.Created);
        }
        finally { Directory.Delete(files.Directory, true); }
    }

    /// <summary>站点默认一小时，延长或缩短配置时按最新的期限回收已缓存会话。</summary>
    [Fact]
    public void SavedIdleTimeoutAppliesToExistingSession()
    {
        var files = CreateFixture();
        try
        {
            var clock = new ManualClock();
            var factory = new SwitchingAnomalibOptionsFactory();
            var settings = new OnnxRuntimeSettingsStore(Path.Combine(files.Directory, "settings.json"));
            using var inference = new AnomalibOnnxInference(factory, clock, settings);
            using (inference.Acquire(files.Model, files.Manifest)) { }
            clock.Advance(TimeSpan.FromMinutes(2));
            inference.ExpireIdleSessions();
            using (inference.Acquire(files.Model, files.Manifest)) { }
            Assert.Equal(1, factory.Created);

            clock.Advance(TimeSpan.FromSeconds(10));
            settings.SaveIdleTimeout(30);
            inference.ExpireIdleSessions();
            Assert.Equal(1, factory.Created);
            settings.SaveIdleTimeout(5);
            using var next = inference.Acquire(files.Model, files.Manifest);
            Assert.Equal(2, factory.Created);
        }
        finally { Directory.Delete(files.Directory, true); }
    }

    /// <summary>模型切换或失败时释放空闲旧会话，重新使用时必须重建。</summary>
    [Fact]
    public void SwitchingModelsAndNativeFailure_RetireCachedSessions()
    {
        var first = CreateFixture();
        var second = CreateFixture();
        try
        {
            var factory = new SwitchingAnomalibOptionsFactory();
            using var inference = new AnomalibOnnxInference(factory);
            using (var lease = inference.Acquire(first.Model, first.Manifest)) { }
            using (var lease = inference.Acquire(second.Model, second.Manifest)) { lease.Retire(); }
            using (var lease = inference.Acquire(second.Model, second.Manifest)) { }
            using (var lease = inference.Acquire(first.Model, first.Manifest)) { }
            Assert.Equal(4, factory.Created);
        }
        finally { Directory.Delete(first.Directory, true); Directory.Delete(second.Directory, true); }
    }

    /// <summary>生成独立的正常图、常量 ONNX 模型和一致性清单。</summary>
    /// <returns>测试文件路径。</returns>
    private static (string Directory, string Model, string Manifest, string Image) CreateFixture()
    {
        var directory = Path.Combine(Path.GetTempPath(), "anomalib-device-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var bytes = Convert.FromBase64String(Model);
        var model = Path.Combine(directory, "model.onnx");
        var manifest = Path.Combine(directory, "model.manifest.json");
        var image = Path.Combine(directory, "input.png");
        File.WriteAllBytes(model, bytes);
        File.WriteAllText(manifest, $$"""
            {"schemaVersion":"1.0","family":"anomalib","anomalibVersion":"2.6.2","algorithm":"padim","modelSha256":"{{Convert.ToHexStringLower(SHA256.HashData(bytes))}}",
             "input":{"name":"input","elementType":"float32","layout":"nchw","colorSpace":"rgb","width":32,"height":32,"resizeMode":"stretch","valueRange":"zeroToOne","normalizationEmbedded":true},
             "outputs":{"predictionScore":"pred_score","predictionLabel":"pred_label","anomalyMap":"anomaly_map","predictionMask":"pred_mask"},"postProcessing":{"threshold":0.5,"thresholdSource":"syntheticCalibration"} }
            """);
        using var bitmap = new SKBitmap(32, 32);
        bitmap.Erase(SKColors.Gray);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(image, encoded.ToArray());
        return (directory, model, manifest, image);
    }
}
