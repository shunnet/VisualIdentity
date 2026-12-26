using Snet.Yolo.Server;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.models.@enum;
using Xunit;

namespace Snet.Yolo.Test;

/// <summary>验证持久层查询必须按用户归属隔离。</summary>
[Collection("Database")]
public sealed class DataIsolationTests
{
    /// <summary>即使两个用户使用相同工程标识，也只能查询到自己的工程。</summary>
    [Fact]
    public async Task Projects_AreFilteredByOwner()
    {
        var testToken = TestContext.Current.CancellationToken;
        var projects = new ProjectOperate("isolation-test-" + Guid.NewGuid().ToString("N"));
        var projectId = "isolation-" + Guid.NewGuid().ToString("N");
        var firstOwner = "first-" + Guid.NewGuid().ToString("N");
        var secondOwner = "second-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.True((await projects.AddAsync(new ProjectData { owner = firstOwner, projectId = projectId, name = "first" }, testToken)).Status);
            Assert.True((await projects.AddAsync(new ProjectData { owner = secondOwner, projectId = projectId, name = "second" }, testToken)).Status);

            var firstResult = await projects.QueryAsync(firstOwner, projectId, testToken);
            var secondResult = await projects.QueryAsync(secondOwner, projectId, testToken);
            Assert.True(firstResult.GetDetails(out List<ProjectData>? first));
            Assert.True(secondResult.GetDetails(out List<ProjectData>? second));
            Assert.Equal("first", Assert.Single(first!).name);
            Assert.Equal("second", Assert.Single(second!).name);
        }
        finally
        {
            using var cleanupTimeout = TestCleanup.CreateTimeout();
            await projects.DeleteAsync(firstOwner, projectId, cleanupTimeout.Token);
            await projects.DeleteAsync(secondOwner, projectId, cleanupTimeout.Token);
        }
    }

    /// <summary>模型列表和单模型查询不会返回其他用户的模型。</summary>
    [Fact]
    public async Task Models_AreFilteredByOwner()
    {
        var testToken = TestContext.Current.CancellationToken;
        var models = new ManageOperate("model-isolation-test-" + Guid.NewGuid().ToString("N"));
        var owner = "owner-" + Guid.NewGuid().ToString("N");
        var otherOwner = "other-" + Guid.NewGuid().ToString("N");
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".onnx");
        await File.WriteAllBytesAsync(file, [1, 2, 3, 4], testToken);
        var index = 0;
        try
        {
            Assert.True((await models.AddAsync(owner, file, "isolated", OnnxType.ObjectDetection, testToken)).Status);
            var ownResult = await models.QueryByOwnerAsync(owner, testToken);
            Assert.True(ownResult.GetDetails(out List<OnnxData>? ownModels));
            index = Assert.Single(ownModels!, model => model.name == Path.GetFileName(file)).index;

            var otherResult = await models.QueryAsync(otherOwner, index, testToken);
            Assert.False(otherResult.GetDetails(out List<OnnxData>? otherModels) && otherModels is { Count: > 0 });
        }
        finally
        {
            using var cleanupTimeout = TestCleanup.CreateTimeout();
            if (index > 0) { await models.DeleteAsync(owner, index, false, cleanupTimeout.Token); }
            File.Delete(file);
        }
    }

    /// <summary>训练来源的模型复制到验证目录并带稳定时间后缀；删除验证副本不影响源模型下载。</summary>
    [Fact]
    public async Task TrainingModel_DeletionPreservesSourceAndTimestampSuffix()
    {
        var models = new ManageOperate("training-copy-" + Guid.NewGuid().ToString("N"));
        var owner = "training-copy-" + Guid.NewGuid().ToString("N");
        var sourcePath = Path.Combine(Path.GetTempPath(), owner + ".onnx");
        var completedAt = new DateTime(2026, 11, 13, 1, 2, 3, 456, DateTimeKind.Utc).AddTicks(7000);
        var indices = new List<int>();
        var bytes = new byte[] { 1, 2, 3, 4 };
        try
        {
            await File.WriteAllBytesAsync(sourcePath, bytes, TestContext.Current.CancellationToken);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await using var source = File.OpenRead(sourcePath);
                Assert.True((await models.ImportAsync(owner, source, "工程-best.onnx", "训练模型", OnnxType.ObjectDetection,
                    token: TestContext.Current.CancellationToken, trainedAtUtc: completedAt)).Status);
            }
            var listed = await models.ListAvailableByOwnerAsync(owner, TestContext.Current.CancellationToken);
            Assert.Equal(2, listed.Count);
            Assert.Equal(2, listed.Select(model => model.name).Distinct().Count());
            foreach (var model in listed)
            {
                indices.Add(model.index);
                Assert.EndsWith("_" + completedAt.ToLocalTime().ToString("HHmmssffff") + ".onnx", model.name);
                var copy = Path.Combine(model.path!, model.name!);
                Assert.NotEqual(sourcePath, copy);
                Assert.Equal(bytes, await File.ReadAllBytesAsync(copy, TestContext.Current.CancellationToken));
                Assert.True((await models.DeleteAsync(owner, model.index, true, TestContext.Current.CancellationToken)).Status);
                Assert.False(File.Exists(copy));
                Assert.Equal(bytes, await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken));
            }
        }
        finally
        {
            using var cleanupTimeout = TestCleanup.CreateTimeout();
            foreach (var index in indices) { await models.DeleteAsync(owner, index, true, cleanupTimeout.Token); }
            File.Delete(sourcePath);
        }
    }

    /// <summary>模拟删除事务暂存模型到回滚的时间窗，列表刷新不能将文件暂时缺失视作永久删除。</summary>
    [Fact]
    public async Task ModelList_DuringStagedDelete_PreservesRegistrationAfterRollback()
    {
        var token = TestContext.Current.CancellationToken;
        var owner = "staged-delete-" + Guid.NewGuid().ToString("N");
        var models = new ManageOperate(owner);
        var source = Path.Combine(Path.GetTempPath(), owner + ".onnx");
        var staged = source + ".deleting-" + Guid.NewGuid().ToString("N");
        var index = 0;
        try
        {
            await File.WriteAllBytesAsync(source, [1, 2, 3], token);
            Assert.True((await models.AddAsync(owner, source, "fixture", OnnxType.ObjectDetection, token)).Status);
            index = Assert.Single(await models.ListAvailableByOwnerAsync(owner, token)).index;
            File.Move(source, staged);
            Assert.Empty(await models.ListAvailableByOwnerAsync(owner, token));
            File.Move(staged, source);
            Assert.Equal(index, Assert.Single(await models.ListAvailableByOwnerAsync(owner, token)).index);
        }
        finally
        {
            if (index > 0) { await models.DeleteAsync(owner, index, false, CancellationToken.None); }
            File.Delete(staged);
            File.Delete(source);
        }
    }

    /// <summary>Server 上传的模型只进入上传者的列表，并由同一模型管理器删除。</summary>
    [Fact]
    public async Task ImportedModel_IsAvailableOnlyToOwner()
    {
        var testToken = TestContext.Current.CancellationToken;
        var models = new ManageOperate("model-import-test-" + Guid.NewGuid().ToString("N"));
        var owner = "owner-" + Guid.NewGuid().ToString("N");
        var otherOwner = "other-" + Guid.NewGuid().ToString("N");
        var index = 0;
        try
        {
            await using var source = new MemoryStream([1, 2, 3, 4]);
            Assert.True((await models.ImportAsync(owner, source, "sample.onnx", "fixture", OnnxType.ObjectDetection, token: testToken)).Status);
            var uploaded = Assert.Single(await models.ListAvailableByOwnerAsync(owner, testToken));
            index = uploaded.index;
            Assert.True(File.Exists(Path.Combine(uploaded.path!, uploaded.name!)));
            Assert.Empty(await models.ListAvailableByOwnerAsync(otherOwner, testToken));
        }
        finally
        {
            using var cleanupTimeout = TestCleanup.CreateTimeout();
            if (index > 0) { await models.DeleteAsync(owner, index, true, cleanupTimeout.Token); }
        }
    }
}
