namespace Snet.Yolo.Server.anomalib;

using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Snet.Yolo.Server.inference;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

/// <summary>管理用户隔离的 Anomalib 模型注册，自动注册通过门禁的模型并支持人工验证训练导出。</summary>
public sealed class AnomalibModelRegistry
{
    private readonly string _storageRoot;

    /// <summary>Creates a registry rooted in the TASKS training store unless another store is specified.</summary>
    public AnomalibModelRegistry(string? storageRoot = null)
    {
        _storageRoot = Path.GetFullPath(storageRoot ?? Path.Combine(AppContext.BaseDirectory, "train", "anomalib"));
    }

    /// <summary>导入包上限为 2052 MiB，容纳 2 GiB 模型、清单和 ZIP 封装。</summary>
    public const long MaximumPackageBytes = 2052L * 1024 * 1024;

    /// <summary>模型文件大小上限（2 GiB），兼容包含大型特征库的单文件 PatchCore 导出。</summary>
    private const long MaximumModelBytes = 2048L * 1024 * 1024;

    /// <summary>部署清单大小上限（1 MiB）。</summary>
    private const long MaximumManifestBytes = 1024 * 1024;

    /// <summary>模型注册标记的固定文件名。</summary>
    private const string MarkerName = "registered.json";

    /// <summary>JSON 文件读写选项。</summary>
    private static readonly ServerJsonContext JsonContext = new(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>检查门禁、文件位置和模型摘要后原子写入注册标记。</summary>
    public async Task RegisterAsync(AnomalibTrainingArtifact artifact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (!artifact.Parity.CanRegister) { throw new InvalidDataException("Anomalib 模型未通过一致性门禁。"); }
        var projectRoot = ProjectRootFor(artifact.Owner, artifact.ProjectId);
        var artifactDirectory = Path.GetDirectoryName(Path.GetFullPath(artifact.OnnxPath))
            ?? throw new InvalidDataException("ONNX 模型路径无效。");
        if (!artifactDirectory.StartsWith(projectRoot + Path.DirectorySeparatorChar, PathComparison)
            || !string.Equals(Path.GetFileName(artifactDirectory), "artifacts", StringComparison.Ordinal)
            || !string.Equals(Path.GetFullPath(artifact.ManifestPath), Path.Combine(artifactDirectory, "model.manifest.json"), PathComparison)
            || !string.Equals(Path.GetFullPath(artifact.CheckpointPath), Path.Combine(artifactDirectory, "model.ckpt"), PathComparison)
            || !string.Equals(Path.GetFileName(artifact.OnnxPath), "model.onnx", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Anomalib 模型产物不在所属工程的训练目录中。");
        }
        if (!File.Exists(artifact.CheckpointPath)) { throw new InvalidDataException("Anomalib checkpoint 文件缺失。"); }
        var manifest = AnomalibManifestSerializer.Deserialize(await File.ReadAllTextAsync(artifact.ManifestPath, cancellationToken));
        await using var modelStream = new FileStream(artifact.OnnxPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(modelStream, cancellationToken));
        if (!string.Equals(digest, manifest.ModelSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("ONNX 模型摘要与 Anomalib 清单不一致。");
        }
        var marker = new RegistrationMarker(artifact.Owner, artifact.ProjectId, artifact.Model, DateTime.UtcNow, artifact.DatasetSha256);
        await WriteMarkerAsync(artifactDirectory, marker, overwrite: true, cancellationToken);
    }

    /// <summary>显式将完整训练导出加入验证列表，保留原件并复用已有登记。</summary>
    public async Task<bool> AddTrainingExportToValidationAsync(string owner, string projectId, string runId, CancellationToken cancellationToken = default)
    {
        if (await FindAsync(owner, projectId, runId, cancellationToken) is not null) { return true; }
        var export = await FindTrainingExportAsync(owner, projectId, runId, cancellationToken);
        if (export is null) { return false; }
        var (onnxPath, _, _, manifest) = export.Value;
        ValidateOnnxContract(onnxPath, manifest);
        var model = Enum.GetValues<AnomalibModelKind>().Single(kind => ModelAlgorithm(kind) == manifest.Algorithm);
        var directory = Path.GetDirectoryName(onnxPath)!;
        try
        {
            await WriteMarkerAsync(directory, new(owner, projectId, model, DateTime.UtcNow, string.Empty), overwrite: false, cancellationToken);
        }
        catch (IOException) when (File.Exists(Path.Combine(directory, MarkerName)))
        {
            // 并发登记时保留先写入的模型名称与时间。
            return await FindAsync(owner, projectId, runId, cancellationToken) is not null;
        }
        return true;
    }

    /// <summary>原子发布注册标记，读取方始终看到完整记录。</summary>
    private static async Task WriteMarkerAsync(string directory, RegistrationMarker marker, bool overwrite, CancellationToken cancellationToken)
    {
        var markerPath = Path.Combine(directory, MarkerName);
        var temporaryPath = markerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(marker, JsonContext.RegistrationMarker), cancellationToken);
            File.Move(temporaryPath, markerPath, overwrite);
        }
        finally { if (File.Exists(temporaryPath)) { File.Delete(temporaryPath); } }
    }

    /// <summary>列出指定登录用户已通过门禁的模型；无效或残缺的标记会被忽略。</summary>
    public async Task<IReadOnlyList<RegisteredAnomalibModel>> ListAsync(string owner, CancellationToken cancellationToken = default)
    {
        var ownerRoot = TrainingStoragePath.OwnerDirectory(_storageRoot, owner);
        if (!Directory.Exists(ownerRoot)) { return []; }
        var models = new List<RegisteredAnomalibModel>();
        foreach (var projectDirectory in Directory.EnumerateDirectories(ownerRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var projectId = Path.GetFileName(projectDirectory);
            foreach (var runDirectory in Directory.EnumerateDirectories(projectDirectory, "anomalib-run-*", SearchOption.TopDirectoryOnly))
            {
                var directory = Path.Combine(runDirectory, "artifacts");
                var markerPath = Path.Combine(directory, MarkerName);
                var onnxPath = Path.Combine(directory, "model.onnx");
                var manifestPath = Path.Combine(directory, "model.manifest.json");
                if (!File.Exists(markerPath) || !File.Exists(onnxPath) || !File.Exists(manifestPath)) { continue; }
                try
                {
                    var marker = JsonSerializer.Deserialize(await File.ReadAllTextAsync(markerPath, cancellationToken), JsonContext.RegistrationMarker);
                    if (marker is null || !string.Equals(marker.Owner, owner, StringComparison.Ordinal)
                        || !string.Equals(marker.ProjectId, projectId, StringComparison.Ordinal)
                        || !Enum.IsDefined(marker.Model)) { continue; }
                    var isTrainingModel = !projectId.StartsWith("import-", StringComparison.Ordinal)
                        || !string.IsNullOrEmpty(marker.DatasetSha256) || File.Exists(Path.Combine(directory, "model.ckpt"));
                    var completedAt = isTrainingModel ? File.GetLastWriteTimeUtc(manifestPath) : (DateTime?)null;
                    var defaultName = $"{AnomalibModelCatalog.Get(marker.Model).DisplayName} · {projectId}";
                    if (completedAt is DateTime time) { defaultName = global::Snet.Yolo.Server.models.TrainingModelName.Append(defaultName, time); }
                    models.Add(new RegisteredAnomalibModel
                    {
                        Name = string.IsNullOrWhiteSpace(marker.Name) ? defaultName : marker.Name,
                        Description = marker.Description ?? string.Empty,
                        HasCustomName = !string.IsNullOrWhiteSpace(marker.Name),
                        IsTrainingModel = isTrainingModel,
                        TrainingCompletedAtUtc = completedAt,
                        ProjectId = projectId,
                        RunId = Path.GetFileName(runDirectory),
                        Model = marker.Model,
                        OnnxPath = onnxPath,
                        ManifestPath = manifestPath,
                        RegisteredAtUtc = marker.RegisteredAtUtc,
                    });
                }
                catch (JsonException) { /* 损坏的标记不能进入验证模型列表。 */ }
            }
        }
        return models.OrderByDescending(static model => model.RegisteredAtUtc).ToArray();
    }

    /// <summary>导入本系统的 ONNX 与解析清单 ZIP 包；校验摘要和图契约后才注册。</summary>
    public async Task<RegisteredAnomalibModel> ImportAsync(string owner, Stream package, string name, string description,
        AnomalibModelKind modelKind, IProgress<long>? uploadProgress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentNullException.ThrowIfNull(package);
        name = name?.Trim() ?? string.Empty;
        description = description?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 120 || description.Length > 1000) { throw new AnomalibModelImportException("AnomalibImportInvalidDetails"); }
        _ = AnomalibModelCatalog.Get(modelKind);

        var projectId = "import-" + Guid.NewGuid().ToString("N");
        var runId = "anomalib-run-" + Guid.NewGuid().ToString("N");
        var projectRoot = ProjectRootFor(owner, projectId);
        if (Directory.Exists(projectRoot)) { throw new IOException("模型导入目录已存在。"); }
        var artifactDirectory = Path.Combine(projectRoot, runId, "artifacts");
        var packagePath = Path.Combine(projectRoot, "package.tmp");
        var onnxPath = Path.Combine(artifactDirectory, "model.onnx");
        var manifestPath = Path.Combine(artifactDirectory, "model.manifest.json");
        var markerPath = Path.Combine(artifactDirectory, MarkerName);
        var temporaryMarkerPath = markerPath + ".tmp";
        var completed = false;
        Directory.CreateDirectory(artifactDirectory);
        try
        {
            await using (var destination = new FileStream(packagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.Asynchronous))
            {
                await CopyLimitedAsync(package, destination, MaximumPackageBytes, cancellationToken, uploadProgress);
            }

            using var archive = ZipFile.OpenRead(packagePath);
            if (archive.Entries.Count != 2
                || archive.GetEntry("model.onnx") is not { } modelEntry
                || archive.GetEntry("model.manifest.json") is not { } manifestEntry
                || modelEntry.Length <= 0
                || manifestEntry.Length is <= 0 or > MaximumManifestBytes)
            {
                throw new AnomalibModelImportException("AnomalibPackageRequired");
            }
            if (modelEntry.Length > MaximumModelBytes) { throw new AnomalibModelImportException("AnomalibPackageTooLarge"); }
            string manifestJson;
            await using (var manifestStream = manifestEntry.Open())
            await using (var text = new MemoryStream())
            {
                await CopyLimitedAsync(manifestStream, text, MaximumManifestBytes, cancellationToken);
                manifestJson = System.Text.Encoding.UTF8.GetString(text.ToArray());
            }
            var manifest = AnomalibManifestSerializer.Deserialize(manifestJson);
            if (manifest.Algorithm != ModelAlgorithm(modelKind)) { throw new AnomalibModelImportException("AnomalibPackageTypeMismatch"); }
            await using (var source = modelEntry.Open())
            await using (var destination = new FileStream(onnxPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.Asynchronous))
            {
                await CopyLimitedAsync(source, destination, MaximumModelBytes, cancellationToken);
            }
            await using (var modelStream = new FileStream(onnxPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(modelStream, cancellationToken));
                if (!string.Equals(digest, manifest.ModelSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new AnomalibModelImportException("AnomalibPackageHashMismatch");
                }
            }
            ValidateOnnxContract(onnxPath, manifest);
            await File.WriteAllTextAsync(manifestPath, AnomalibManifestSerializer.Serialize(manifest), cancellationToken);
            var registeredAtUtc = DateTime.UtcNow;
            var marker = new RegistrationMarker(owner, projectId, modelKind, registeredAtUtc, string.Empty, name, description);
            await File.WriteAllTextAsync(temporaryMarkerPath, JsonSerializer.Serialize(marker, JsonContext.RegistrationMarker), cancellationToken);
            File.Move(temporaryMarkerPath, markerPath);
            completed = true;
            return new RegisteredAnomalibModel
            {
                Name = name,
                Description = description,
                HasCustomName = true,
                ProjectId = projectId,
                RunId = runId,
                Model = modelKind,
                OnnxPath = onnxPath,
                ManifestPath = manifestPath,
                RegisteredAtUtc = registeredAtUtc,
            };
        }
        catch (AnomalibManifestException error) { throw new AnomalibModelImportException("AnomalibPackageInvalid", error); }
        catch (OnnxRuntimeException error) { throw new AnomalibModelImportException("AnomalibPackageContractMismatch", error); }
        catch (AnomalibOnnxContractException error) { throw new AnomalibModelImportException("AnomalibPackageContractMismatch", error); }
        catch (AnomalibModelImportException) { throw; }
        catch (InvalidDataException error) { throw new AnomalibModelImportException("AnomalibPackageInvalid", error); }
        finally
        {
            if (File.Exists(packagePath)) { File.Delete(packagePath); }
            if (File.Exists(temporaryMarkerPath)) { File.Delete(temporaryMarkerPath); }
            if (!completed)
            {
                if (File.Exists(markerPath)) { File.Delete(markerPath); }
                if (File.Exists(manifestPath)) { File.Delete(manifestPath); }
                if (File.Exists(onnxPath)) { File.Delete(onnxPath); }
                if (Directory.Exists(artifactDirectory)) { Directory.Delete(artifactDirectory); }
                var runDirectory = Path.GetDirectoryName(artifactDirectory)!;
                if (Directory.Exists(runDirectory)) { Directory.Delete(runDirectory); }
                if (Directory.Exists(projectRoot)) { Directory.Delete(projectRoot); }
            }
        }
    }

    /// <summary>在复制时严格限制解压前后字节数。</summary>
    private static async Task CopyLimitedAsync(Stream source, Stream destination, long limit, CancellationToken cancellationToken,
        IProgress<long>? progress = null)
    {
        var buffer = new byte[256 * 1024];
        long copied = 0;
        var lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            copied += count;
            if (copied > limit) { throw new AnomalibModelImportException("AnomalibPackageTooLarge"); }
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            if (progress is not null && System.Diagnostics.Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 100)
            {
                progress.Report(copied);
                lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }
        progress?.Report(copied);
    }

    /// <summary>将页面选择的模型种类映射为部署清单中的算法名称。</summary>
    private static AnomalibAlgorithm ModelAlgorithm(AnomalibModelKind kind) => kind switch
    {
        AnomalibModelKind.Padim => AnomalibAlgorithm.Padim,
        AnomalibModelKind.EfficientAdSmall => AnomalibAlgorithm.EfficientAdSmall,
        AnomalibModelKind.PatchCore => AnomalibAlgorithm.PatchCore,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>以 CPU 加载 ONNX 并核对输入及四个输出，避免导入不可用或错配的模型。</summary>
    private static void ValidateOnnxContract(string path, AnomalibModelManifest manifest)
    {
        using var session = new InferenceSession(OnnxModelPath.ForRuntime(path));
        if (!session.InputMetadata.TryGetValue(manifest.Input.Name, out var input)
            || input.ElementDataType != TensorElementType.Float
            || input.Dimensions.Length != 4
            || input.Dimensions[1] is not (-1 or 3)
            || input.Dimensions[2] is not (-1 or 0) && input.Dimensions[2] != manifest.Input.Height
            || input.Dimensions[3] is not (-1 or 0) && input.Dimensions[3] != manifest.Input.Width)
        {
            throw new AnomalibModelImportException("AnomalibPackageContractMismatch");
        }
        _ = AnomalibOutputContractDiscovery.Discover(manifest,
            session.OutputMetadata.Select(pair => new OnnxTensorDescriptor(pair.Key, ToElementType(pair.Value.ElementDataType),
                pair.Value.Dimensions.Select(static dimension => (long)dimension))));
    }

    /// <summary>将 ONNX Runtime 数据类型映射为严格输出契约的数据类型。</summary>
    private static OnnxTensorElementType ToElementType(TensorElementType type) => type switch
    {
        TensorElementType.Float => OnnxTensorElementType.Float32,
        TensorElementType.Double => OnnxTensorElementType.Float64,
        TensorElementType.Int64 => OnnxTensorElementType.Int64,
        TensorElementType.UInt8 => OnnxTensorElementType.UInt8,
        TensorElementType.Bool => OnnxTensorElementType.Boolean,
        _ => throw new AnomalibOnnxContractException("Anomalib ONNX 输出含不支持的元素类型：" + type),
    };

    /// <summary>按工程和运行标识读取用户自己的模型，避免由请求参数拼装任意文件路径。</summary>
    public async Task<RegisteredAnomalibModel?> FindAsync(string owner, string projectId, string runId, CancellationToken cancellationToken = default)
    {
        if (!IsSafeSegment(projectId) || !runId.StartsWith("anomalib-run-", StringComparison.Ordinal)
            || !IsSafeSegment(runId)) { return null; }
        return (await ListAsync(owner, cancellationToken)).FirstOrDefault(model => model.ProjectId == projectId && model.RunId == runId);
    }

    /// <summary>Updates display metadata without changing the algorithm bound to the ONNX manifest.</summary>
    public async Task<bool> UpdateAsync(string owner, string projectId, string runId, string name,
        string? description, CancellationToken cancellationToken = default)
    {
        name = name?.Trim() ?? string.Empty;
        description = description?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 120 || description.Length > 1000)
        {
            throw new AnomalibModelImportException("AnomalibImportInvalidDetails");
        }
        var model = await FindAsync(owner, projectId, runId, cancellationToken);
        if (model is null) { return false; }
        var markerPath = Path.Combine(Path.GetDirectoryName(model.OnnxPath)!, MarkerName);
        var marker = JsonSerializer.Deserialize(await File.ReadAllTextAsync(markerPath, cancellationToken), JsonContext.RegistrationMarker)
            ?? throw new InvalidDataException("Anomalib model registration is invalid.");
        var temporaryPath = markerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath,
                JsonSerializer.Serialize(marker with { Name = name, Description = description }, JsonContext.RegistrationMarker), cancellationToken);
            File.Move(temporaryPath, markerPath, overwrite: true);
            return true;
        }
        finally { if (File.Exists(temporaryPath)) { File.Delete(temporaryPath); } }
    }

    /// <summary>移除验证模型：训练模型仅撤销注册，上传模型删除托管副本；保留原始训练产物。</summary>
    public async Task<bool> DeleteAsync(string owner, string projectId, string runId, CancellationToken cancellationToken = default)
    {
        var model = await FindAsync(owner, projectId, runId, cancellationToken);
        if (model is null) { return false; }
        var projectRoot = ProjectRootFor(owner, projectId);
        var runDirectory = Path.GetFullPath(Path.Combine(projectRoot, runId));
        var artifactDirectory = Path.GetFullPath(Path.Combine(runDirectory, "artifacts"));
        if (!runDirectory.StartsWith(projectRoot + Path.DirectorySeparatorChar, PathComparison)
            || !string.Equals(Path.GetDirectoryName(artifactDirectory), runDirectory, PathComparison)
            || (new DirectoryInfo(projectRoot).Attributes & FileAttributes.ReparsePoint) != 0
            || (new DirectoryInfo(runDirectory).Attributes & FileAttributes.ReparsePoint) != 0
            || (new DirectoryInfo(artifactDirectory).Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("模型产物目录无效。");
        }
        cancellationToken.ThrowIfCancellationRequested();
        // 训练产物还由训练指标页引用；验证页只撤销注册，绝不删除源 ONNX、清单或 checkpoint。
        if (model.IsTrainingModel) { File.Delete(Path.Combine(artifactDirectory, MarkerName)); }
        else { Directory.Delete(artifactDirectory, recursive: true); }
        return true;
    }

    /// <summary>将 ONNX 模型和必需的解析清单流式写入 ZIP，不包含可执行 pickle checkpoint。</summary>
    public static async Task WritePackageAsync(RegisteredAnomalibModel model, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        await WritePackageFilesAsync(model.OnnxPath, model.ManifestPath, destination, cancellationToken);
    }

    /// <summary>将模型与清单流式写入相同格式的 ZIP，供已注册模型和待人工验证的训练产物复用。</summary>
    /// <param name="onnxPath">可信 ONNX 路径。</param>
    /// <param name="manifestPath">可信清单路径。</param>
    /// <param name="destination">目标流。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private static async Task WritePackageFilesAsync(string onnxPath, string manifestPath, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        using var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var (path, name) in new[] { (onnxPath, "model.onnx"), (manifestPath, "model.manifest.json") })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var target = entry.Open();
            await source.CopyToAsync(target, cancellationToken);
        }
    }

    /// <summary>先在模型产物目录生成临时 ZIP，再以可寻址文件流下载；关闭响应流时自动删除临时文件。</summary>
    public static async Task<FileStream> OpenPackageDownloadAsync(RegisteredAnomalibModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        return await OpenPackageFilesAsync(model.OnnxPath, model.ManifestPath, cancellationToken);
    }

    /// <summary>下载当前用户已完整导出的训练模型包，不改变校准或注册状态。</summary>
    /// <param name="owner">当前登录用户。</param>
    /// <param name="projectId">工程标识。</param>
    /// <param name="runId">训练运行标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>关闭时自动删除临时 ZIP 的下载流；产物不可用时为空。</returns>
    public async Task<FileStream?> OpenTrainingPackageDownloadAsync(string owner, string projectId, string runId, CancellationToken cancellationToken = default)
    {
        var paths = await FindTrainingExportAsync(owner, projectId, runId, cancellationToken);
        return paths is null ? null : await OpenPackageFilesAsync(paths.Value.Onnx, paths.Value.Manifest, cancellationToken);
    }

    /// <summary>下载当前用户训练产生的完整逐图 JSON 校准报告。</summary>
    /// <param name="owner">当前登录用户。</param>
    /// <param name="projectId">工程标识。</param>
    /// <param name="runId">训练运行标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>报告下载流；完整导出不可用时为空。</returns>
    public async Task<FileStream?> OpenTrainingReportDownloadAsync(string owner, string projectId, string runId, CancellationToken cancellationToken = default)
    {
        var paths = await FindTrainingExportAsync(owner, projectId, runId, cancellationToken);
        return paths is null ? null : new FileStream(paths.Value.Report, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    /// <summary>下载当前用户训练产生的单个 ONNX 模型文件（不含清单），供只需要 ONNX 的场景使用。</summary>
    /// <param name="owner">当前登录用户。</param>
    /// <param name="projectId">工程标识。</param>
    /// <param name="runId">训练运行标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>模型文件下载流；完整导出不可用时为空。</returns>
    public async Task<FileStream?> OpenTrainingModelDownloadAsync(string owner, string projectId, string runId, CancellationToken cancellationToken = default)
    {
        var paths = await FindTrainingExportAsync(owner, projectId, runId, cancellationToken);
        return paths is null ? null : new FileStream(paths.Value.Onnx, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    /// <summary>按所有者定位完整训练导出并检查清单和摘要；任何客户端路径都不直接用于读取。</summary>
    /// <param name="owner">当前登录用户。</param>
    /// <param name="projectId">工程目录片段。</param>
    /// <param name="runId">固定前缀和 GUID 组成的运行片段。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>校验后的三项文件路径，未完成或无权访问时为空。</returns>
    private async Task<(string Onnx, string Manifest, string Report, AnomalibModelManifest Contract)?> FindTrainingExportAsync(string owner, string projectId, string runId, CancellationToken cancellationToken)
    {
        const string prefix = "anomalib-run-";
        if (!IsSafeSegment(projectId) || !IsSafeSegment(runId) || !runId.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(runId[prefix.Length..], "N", out _)) { return null; }
        var ownerRoot = TrainingStoragePath.OwnerDirectory(_storageRoot, owner);
        var projectRoot = ProjectRootFor(owner, projectId);
        var runRoot = Path.Combine(projectRoot, runId);
        var artifactRoot = Path.Combine(runRoot, "artifacts");
        var onnx = Path.Combine(artifactRoot, "model.onnx");
        var manifestPath = Path.Combine(artifactRoot, "model.manifest.json");
        var reportPath = Path.Combine(runRoot, "result.json");
        foreach (var path in new[] { ownerRoot, projectRoot, runRoot, artifactRoot, onnx, manifestPath, reportPath })
        {
            if (!Path.Exists(path)) { return null; }
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) { throw new InvalidDataException("训练导出路径包含不允许的链接。"); }
        }
        var report = AnomalibParityResult.Parse(await File.ReadAllTextAsync(reportPath, cancellationToken));
        if (!report.ExportSucceeded) { return null; }
        var manifest = AnomalibManifestSerializer.Deserialize(await File.ReadAllTextAsync(manifestPath, cancellationToken));
        await using var model = new FileStream(onnx, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(model, cancellationToken));
        if (!string.Equals(digest, manifest.ModelSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("训练模型摘要与清单不一致。");
        }
        return (onnx, manifestPath, reportPath, manifest);
    }

    /// <summary>在产物目录生成有界磁盘 ZIP，避免将大型特征库加载到托管内存。</summary>
    /// <param name="onnxPath">可信模型路径。</param>
    /// <param name="manifestPath">可信清单路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>响应结束自动清理的临时下载流。</returns>
    private static async Task<FileStream> OpenPackageFilesAsync(string onnxPath, string manifestPath, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(onnxPath) ?? throw new InvalidDataException("模型文件路径无效。");
        var temporaryPath = Path.Combine(directory, $".download-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
            {
                await WritePackageFilesAsync(onnxPath, manifestPath, output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
            return new FileStream(temporaryPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        }
        catch
        {
            if (File.Exists(temporaryPath)) { File.Delete(temporaryPath); }
            throw;
        }
    }

    /// <summary>生成用户和工程限定的训练目录。</summary>
    public static string ProjectRoot(string owner, string projectId)
    {
        if (!IsSafeSegment(projectId)) { throw new ArgumentException("工程标识无效。", nameof(projectId)); }
        return Path.GetFullPath(Path.Combine(TrainingStoragePath.OwnerDirectory(Path.Combine(AppContext.BaseDirectory, "train", "anomalib"), owner), projectId));
    }

    private string ProjectRootFor(string owner, string projectId)
    {
        if (!IsSafeSegment(projectId)) { throw new ArgumentException("工程标识无效。", nameof(projectId)); }
        return Path.GetFullPath(Path.Combine(TrainingStoragePath.OwnerDirectory(_storageRoot, owner), projectId));
    }

    /// <summary>检查单个 URL 或目录片段不会越出父目录。</summary>
    private static bool IsSafeSegment(string value)
        => !string.IsNullOrWhiteSpace(value) && value == Path.GetFileName(value) && value is not "." and not "..";

    /// <summary>按当前操作系统比较规范化路径。</summary>
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>磁盘上仅保存可核验的注册元数据，不保存客户端传入的路径。</summary>
    internal sealed record RegistrationMarker(string Owner, string ProjectId, AnomalibModelKind Model, DateTime RegisteredAtUtc, string DatasetSha256,
        string? Name = null, string? Description = null);
}
