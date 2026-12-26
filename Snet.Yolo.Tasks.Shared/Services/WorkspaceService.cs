namespace Snet.Yolo.Tasks.Services;

using Snet.Yolo.Server;
using Snet.Yolo.Server.models;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Tasks.Core.Models;
using Snet.Yolo.Tasks.Core.Workspace;
using System.Collections.Concurrent;
using System.Text.Json;

/// <summary>
/// 工程工作区服务：持久化迁移到 Snet.Yolo.Server（规范化 Project/Task 表）。
/// </summary>
public sealed class WorkspaceService
{
    private readonly ProjectOperate _projects;
    private readonly ProjectTaskOperate _tasks;
    private readonly TrainingService _training;
    private readonly AnomalibWorkflowService? _anomalibWorkflow;
    private readonly CurrentUserContext _currentUser;
    private readonly ILogger<WorkspaceService> _logger;
    private readonly ConcurrentDictionary<string, int> _projectIds = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProjectWriteLocks = new(StringComparer.Ordinal);

    // 固定数量的异步锁按用户分组，防止多个页面同时创建同名工程，不长期保存用户名。
    private static readonly SemaphoreSlim[] CreationLocks = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public WorkspaceService(ProjectOperate projects, ProjectTaskOperate tasks, TrainingService training, CurrentUserContext currentUser, ILogger<WorkspaceService> logger, AnomalibWorkflowService? anomalibWorkflow = null)
    {
        _projects = projects;
        _tasks = tasks;
        _training = training;
        _anomalibWorkflow = anomalibWorkflow;
        _currentUser = currentUser;
        _logger = logger;
    }

    /// <summary>列出当前用户指定类型的工程；默认仅返回历史兼容的 YOLO 工程。</summary>
    /// <param name="kind">需要列出的工程类型。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<List<WorkspaceProject>> ListProjectsAsync(ProjectKind kind = ProjectKind.Yolo, CancellationToken ct = default)
    {
        var owner = await _currentUser.GetRequiredUserNameAsync();
        var q = await _projects.QueryByOwnerAsync(owner, kind, ct);
        if (!q.GetDetails(out List<ProjectData>? list) || list is null) { return new(); }
        var result = new List<WorkspaceProject>();
        foreach (var p in list) { result.Add(await BuildProject(p, ct)); }
        return result.OrderByDescending(x => x.UpdatedAt).ToList();
    }

    /// <summary>只读取当前用户指定类型的工程名称，不加载任务与图片。</summary>
    public async Task<IReadOnlyDictionary<string, string>> ListProjectNamesAsync(ProjectKind kind, CancellationToken ct = default)
    {
        var owner = await _currentUser.GetRequiredUserNameAsync();
        return await _projects.ReadProjectNamesAsync(owner, kind, ct);
    }

    public async Task<WorkspaceProject?> GetProjectAsync(string projectId, CancellationToken ct = default)
        => await GetProjectForOwnerAsync(await _currentUser.GetRequiredUserNameAsync(), projectId, ct);

    /// <summary>读取当前用户且类型匹配的工程，类型不匹配时返回空。</summary>
    /// <param name="projectId">工程唯一标识。</param>
    /// <param name="kind">期望的工程类型。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<WorkspaceProject?> GetProjectAsync(string projectId, ProjectKind kind, CancellationToken ct = default)
    {
        var project = await GetProjectAsync(projectId, ct);
        return project?.Kind == kind ? project : null;
    }

    internal async Task<WorkspaceProject?> GetProjectForOwnerAsync(string owner, string projectId, CancellationToken ct = default)
    {
        var q = await _projects.QueryAsync(owner, projectId, ct);
        if (!q.GetDetails(out List<ProjectData>? list) || list is not { Count: > 0 }) { return null; }
        EnsureLegacyProjectDirectory(owner, projectId);
        return await BuildProject(list[0], ct);
    }

    private async Task<WorkspaceProject> BuildProject(ProjectData p, CancellationToken ct)
    {
        _projectIds[CacheKey(p.owner, p.projectId)] = p.id;
        var wp = new WorkspaceProject
        {
            Id = p.projectId,
            Name = p.name,
            Description = p.describe,
            Kind = p.kind,
            OverlayOpacity = p.overlayOpacity,
            LabelConfigXml = p.labelConfigXml,
            CreatedAt = p.createTime,
            UpdatedAt = p.updateTime,
        };
        var tasks = await _tasks.ReadTaskSnapshotsAsync(p.id, ct);
        wp.Tasks = tasks.Select(DeserializeTask).ToList();
        wp.StorageFingerprint = Fingerprint(wp);
        return wp;
    }

    /// <summary>在同一用户的创建锁内按工程类型检查重名并创建，仅查询工程元数据。</summary>
    /// <returns>同类工程已存在同名记录时返回 false，读取或写入失败则抛出异常。</returns>
    public async Task<bool> TryCreateProjectAsync(WorkspaceProject project, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project.Name);
        project.Name = project.Name.Trim();
        var owner = await _currentUser.GetRequiredUserNameAsync();
        var gate = CreationLocks[(uint)StringComparer.Ordinal.GetHashCode(owner) % CreationLocks.Length];
        await gate.WaitAsync(ct);
        try
        {
            var existing = await _projects.ReadProjectNamesAsync(owner, project.Kind, ct);
            if (existing.Values.Contains(project.Name, StringComparer.OrdinalIgnoreCase)) { return false; }
            await SaveProjectAsync(project, ct);
            return true;
        }
        finally { gate.Release(); }
    }

    public async Task SaveProjectAsync(WorkspaceProject project, CancellationToken ct = default)
    {
        var owner = await _currentUser.GetRequiredUserNameAsync();
        var key = CacheKey(owner, project.Id);
        var writeLock = ProjectWriteLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await writeLock.WaitAsync(ct);
        try
        {
            await SaveProjectLockedAsync(project, owner, key, ct);
        }
        finally { writeLock.Release(); }
    }

    private async Task SaveProjectLockedAsync(WorkspaceProject project, string owner, string key, CancellationToken ct)
    {
        var pd = new ProjectData { owner = owner, projectId = project.Id, name = project.Name, describe = project.Description, kind = project.Kind, overlayOpacity = project.OverlayOpacity, labelConfigXml = project.LabelConfigXml };
        var find = await _projects.QueryAsync(owner, project.Id, ct);
        ct.ThrowIfCancellationRequested();
        if (find.GetDetails(out List<ProjectData>? exist) && exist is { Count: > 0 })
        {
            var current = await BuildProject(exist[0], ct);
            if (project.StorageFingerprint != current.StorageFingerprint)
            { throw new InvalidOperationException("工程已被其他操作修改，请刷新后重试，避免覆盖已保存的标注。"); }
            pd.id = exist[0].id;
            pd.createTime = exist[0].createTime;
        }
        else
        {
            if (project.StorageFingerprint is not null)
            { throw new InvalidOperationException("工程已删除，不能通过旧快照重新创建。"); }
            // DBOperate 在无记录与异常时都返回失败。新建前独立确认工程确实不存在。
            var names = await _projects.ReadProjectNamesAsync(owner, null, ct);
            if (names.ContainsKey(project.Id)) { throw new InvalidOperationException("工程已存在，请刷新后重试。"); }
            var add = await _projects.AddAsync(pd, ct);
            if (!add.Status) { throw new InvalidOperationException(add.Message ?? $"Project '{project.Id}' could not be created."); }
            var after = await _projects.QueryAsync(owner, project.Id, ct);
            if (!after.GetDetails(out List<ProjectData>? list) || list is not { Count: > 0 }) { throw new InvalidOperationException($"Project '{project.Id}' could not be loaded after creation."); }
            pd.id = list[0].id;
        }
        _projectIds[key] = pd.id;
        await PopulateTasks(pd.id, project, ct, metadata: pd);
        project.UpdatedAt = pd.updateTime;
        project.StorageFingerprint = Fingerprint(project);
    }

    /// <summary>在同一工程写锁内批量保存删除结果，并清理不再被任何任务引用的图片。</summary>
    public async Task<int> DeleteTasksAsync(WorkspaceProject project, IReadOnlyCollection<AnnotationTask> selected, CancellationToken ct = default)
    {
        var owner = await _currentUser.GetRequiredUserNameAsync();
        var key = CacheKey(owner, project.Id);
        var writeLock = ProjectWriteLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await writeLock.WaitAsync(ct);
        try
        {
            if (project.StorageFingerprint is null) { throw new InvalidOperationException("工程尚未保存，请刷新后重新选择。"); }
            var targets = selected.ToHashSet();
            if (targets.Count == 0) { return 0; }
            var previous = project.Tasks;
            var removed = previous.Where(targets.Contains).ToArray();
            if (removed.Length != targets.Count) { throw new InvalidOperationException("选择的图片已发生变化，请刷新后重新选择。"); }
            project.Tasks = previous.Where(task => !targets.Contains(task)).ToList();
            try { await SaveProjectLockedAsync(project, owner, key, ct); }
            catch { project.Tasks = previous; throw; }
            // 文件路径会解码 URL；Windows 文件名还不区分大小写，比较引用时需保持同样的规则。
            static string? FileKey(string? url) => url is null ? null : Uri.UnescapeDataString(url);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var retained = project.Tasks.Select(task => FileKey(task.Data?["image"]?.ToString())).ToHashSet(comparer);
            var unused = removed.Select(task => task.Data?["image"]?.ToString()).Where(url => !retained.Contains(FileKey(url))).Distinct(comparer);
            await DeleteUploadedFilesAsync(project.Id, unused);
            return removed.Length;
        }
        finally { writeLock.Release(); }
    }

    /// <summary>导入仅追加任务；在写锁内读取最新任务，保留上传期间保存的标注。</summary>
    /// <param name="source">导入开始时读取的工程及标签配置。</param>
    /// <param name="added">本次新增任务，编号在提交时重新分配。</param>
    /// <param name="labelConfigXml">ZIP 导入合并后的标签配置；普通图片导入不修改配置。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task AppendTasksAsync(WorkspaceProject source, IReadOnlyList<AnnotationTask> added, string? labelConfigXml = null, CancellationToken ct = default)
    {
        var owner = await _currentUser.GetRequiredUserNameAsync();
        var writeLock = ProjectWriteLocks.GetOrAdd(CacheKey(owner, source.Id), static _ => new SemaphoreSlim(1, 1));
        await writeLock.WaitAsync(ct);
        try
        {
            var query = await _projects.QueryAsync(owner, source.Id, ct);
            if (!query.GetDetails(out List<ProjectData>? rows) || rows is not { Count: > 0 })
            { throw new InvalidOperationException("工程已删除，导入已取消。"); }
            var current = await BuildProject(rows[0], ct);
            if (current.LabelConfigXml != source.LabelConfigXml)
            { throw new InvalidOperationException("导入期间标签配置已修改，请刷新后重新导入。"); }
            var nextId = current.Tasks.Count == 0 ? 1 : current.Tasks.Max(task => task.Id ?? 0) + 1;
            foreach (var task in added) { task.Id = nextId++; current.Tasks.Add(task); }
            if (labelConfigXml is not null) { current.LabelConfigXml = labelConfigXml; }
            rows[0].labelConfigXml = current.LabelConfigXml;
            await PopulateTasks(rows[0].id, current, ct, metadata: rows[0]);
        }
        finally { writeLock.Release(); }
    }

    /// <summary>仅更新叠加透明度，不把标注器缓存的任务集合写回数据库。</summary>
    /// <param name="projectId">工程唯一标识。</param>
    /// <param name="opacity">新的叠加透明度。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task SaveOverlayOpacityAsync(string projectId, double opacity, CancellationToken ct = default)
    {
        var owner = await _currentUser.GetRequiredUserNameAsync();
        var writeLock = ProjectWriteLocks.GetOrAdd(CacheKey(owner, projectId), static _ => new SemaphoreSlim(1, 1));
        await writeLock.WaitAsync(ct);
        try
        {
            var query = await _projects.QueryAsync(owner, projectId, ct);
            if (!query.GetDetails(out List<ProjectData>? rows) || rows is not { Count: > 0 })
            { throw new InvalidOperationException("工程不存在或已删除。"); }
            rows[0].overlayOpacity = opacity;
            var result = await _projects.UpdateAsync(rows[0], ct);
            if (!result.Status) { throw new InvalidOperationException(result.Message); }
        }
        finally { writeLock.Release(); }
    }

    /// <summary>只包含实际可编辑内容，不包含时间戳与本地指纹本身。</summary>
    internal static string Fingerprint(WorkspaceProject project) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { project.Id, project.Name, project.Description, project.Kind, project.OverlayOpacity, project.LabelConfigXml, project.Tasks }, TaskJsonOpts)));

    /// <summary>在调用线程立即生成不可变 JSON 快照，供后台保存队列使用。</summary>
    public string CreateTaskSnapshot(AnnotationTask task) => SerializeTask(task);

    /// <summary>只更新一个标注任务。翻页热路径不会再删除并重建工程的全部任务。</summary>
    public async Task SaveTaskSnapshotAsync(string projectId, int taskIndex, long? taskId, string taskJson,
        CancellationToken ct = default, string? expectedLabelConfigXml = null)
    {
        var owner = await _currentUser.GetRequiredUserNameAsync();
        var key = CacheKey(owner, projectId);
        var writeLock = ProjectWriteLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await writeLock.WaitAsync(ct);
        try
        {
            if (!_projectIds.TryGetValue(key, out var storageProjectId) || expectedLabelConfigXml is not null)
            {
                var query = await _projects.QueryAsync(owner, projectId, ct);
                if (!query.GetDetails(out List<ProjectData>? projects) || projects is not { Count: > 0 })
                {
                    throw new InvalidOperationException($"Project '{projectId}' was not found.");
                }
                if (expectedLabelConfigXml is not null && projects[0].labelConfigXml != expectedLabelConfigXml)
                {
                    throw new InvalidOperationException("标签配置已修改，请重新打开标注页后再保存。");
                }
                storageProjectId = projects[0].id;
                _projectIds[key] = storageProjectId;
            }

            var currentRows = await _tasks.QueryTasksAsync(storageProjectId, ct);
            if (!currentRows.GetDetails(out List<TaskData>? rows) || rows is null)
            {
                throw new InvalidOperationException($"Tasks for project '{projectId}' could not be loaded.");
            }
            var currentRow = rows.SingleOrDefault(row => row.taskIndex == taskIndex)
                ?? throw new InvalidOperationException($"Task {taskIndex} no longer exists. Reload the project before saving.");
            var currentTask = DeserializeTask(currentRow);
            if (taskId.HasValue && currentTask.Id != taskId)
            {
                throw new InvalidOperationException("The task order changed in another session. Reload the project before saving.");
            }

            var result = await _tasks.UpdateTaskAsync(new TaskData
            {
                projectId = storageProjectId,
                taskIndex = taskIndex,
                dataJson = taskJson,
            }, ct);
            if (!result.Status) { throw new InvalidOperationException($"Task {taskIndex} could not be saved."); }
        }
        finally { writeLock.Release(); }
    }

    private async Task PopulateTasks(int projectId, WorkspaceProject project, CancellationToken ct, ProjectData? metadata = null)
    {
        // 批量：一次按工程删除 + 一次批量插入（2 次调用，避免 N+1 慢）
        var rows = new List<TaskData>();
        var i = 0;
        foreach (var task in project.Tasks)
        {
            rows.Add(new TaskData { projectId = projectId, taskIndex = i++, dataJson = SerializeTask(task) });
        }
        var saved = await _tasks.ReplaceTasksAsync(projectId, rows, ct, metadata: metadata);
        if (!saved.Status) { throw new InvalidOperationException(saved.Message ?? $"Tasks for project {projectId} could not be saved."); }
    }

    public async Task DeleteProjectAsync(string projectId, CancellationToken ct = default)
    {
        var owner = await _currentUser.GetRequiredUserNameAsync();
        var key = CacheKey(owner, projectId);
        var writeLock = ProjectWriteLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await writeLock.WaitAsync(ct);
        try
        {
            if (_training.IsActive(owner, projectId)) { await _training.StopAsync(owner, projectId); }
            if (_anomalibWorkflow is not null) { await _anomalibWorkflow.StopAndWaitAsync(owner, projectId, ct); }
            var query = await _projects.QueryAsync(owner, projectId, ct);
            if (!query.GetDetails(out List<ProjectData>? projects) || projects is not { Count: > 0 })
            {
                throw new InvalidOperationException($"Project '{projectId}' was not found.");
            }
            var projectResult = await _projects.DeleteAggregateAsync(projects[0].id, owner, projectId, ct);
            if (!projectResult.Status) { throw new InvalidOperationException(projectResult.Message ?? $"Project '{projectId}' could not be deleted."); }
            _projectIds.TryRemove(key, out _);
            _training.ForgetProject(owner, projectId);
            DeleteProjectFiles(owner, projectId);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public async Task DeleteUploadedFilesAsync(string projectId, IEnumerable<string?> imageUrls)
    {
        var owner = await _currentUser.GetRequiredUserNameAsync();
        if (!IsSafeSegment(projectId)) { return; }
        var ownerSegment = UserStoragePath.Segment(owner);
        var projectRoot = Path.GetFullPath(Path.Combine(UploadsRoot, ownerSegment, projectId));
        foreach (var imageUrl in imageUrls)
        {
            if (string.IsNullOrWhiteSpace(imageUrl)) { continue; }
            var prefix = $"/uploads/{ownerSegment}/{projectId}/";
            if (string.Equals(owner, "snet", StringComparison.OrdinalIgnoreCase) && imageUrl.StartsWith($"/uploads/{projectId}/", StringComparison.Ordinal))
            {
                prefix = $"/uploads/{projectId}/";
            }
            if (!imageUrl.StartsWith(prefix, StringComparison.Ordinal)) { continue; }
            var fileName = Uri.UnescapeDataString(imageUrl[prefix.Length..]);
            if (!IsSafeSegment(fileName)) { continue; }
            var file = Path.GetFullPath(Path.Combine(projectRoot, fileName));
            if (!file.StartsWith(projectRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) { continue; }
            try { File.Delete(file); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not delete uploaded image {ImagePath}", file); }
            foreach (var derived in ImagePreviewStore.DerivedPaths(file))   // 预览图与缩略图一并删除
            {
                try { File.Delete(derived); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not delete uploaded image preview {ImagePath}", derived); }
            }
        }
    }

    private static string UploadsRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot", "data", "uploads"));
    private static string TrainingRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "train"));

    private void DeleteProjectFiles(string owner, string projectId)
    {
        if (!IsSafeSegment(projectId)) { return; }
        var ownerSegment = UserStoragePath.Segment(owner);
        DeleteDirectoryUnderRoot(Path.Combine(UploadsRoot, ownerSegment), projectId);
        DeleteDirectoryUnderRoot(TrainingStoragePath.OwnerDirectory(Path.Combine(TrainingRoot, "yolo"), owner), projectId);
        DeleteDirectoryUnderRoot(TrainingStoragePath.OwnerDirectory(Path.Combine(TrainingRoot, "anomalib"), owner), projectId);
    }

    private void DeleteDirectoryUnderRoot(string root, string segment)
    {
        var directory = Path.GetFullPath(Path.Combine(root, segment));
        if (!directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) { return; }
        try { if (Directory.Exists(directory)) { Directory.Delete(directory, true); } }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not delete project directory {ProjectDirectory}", directory); }
    }

    private static bool IsSafeSegment(string value) =>
        !string.IsNullOrWhiteSpace(value) && value == Path.GetFileName(value) && value is not "." and not "..";

    /// <summary>返回当前用户的工程图片目录及受保护访问前缀。</summary>
    public async ValueTask<(string Directory, string UrlPrefix)> GetProjectUploadLocationAsync(string projectId)
    {
        if (!IsSafeSegment(projectId)) { throw new ArgumentException("工程标识无效。", nameof(projectId)); }
        var owner = await _currentUser.GetRequiredUserNameAsync();
        return GetProjectUploadLocationForOwner(owner, projectId);
    }

    /// <summary>供已通过 HTTP 鉴权及工程归属检查的服务解析原图目录，不依赖 Blazor 电路身份提供程序。</summary>
    /// <param name="owner">从可信认证上下文读取的工程所有者。</param>
    /// <param name="projectId">已检查归属的工程标识。</param>
    internal static (string Directory, string UrlPrefix) GetProjectUploadLocationForOwner(string owner, string projectId)
    {
        if (!IsSafeSegment(projectId)) { throw new ArgumentException("工程标识无效。", nameof(projectId)); }
        var ownerSegment = UserStoragePath.Segment(owner);
        var directory = Path.Combine(UploadsRoot, ownerSegment, projectId);
        EnsureLegacyProjectDirectory(owner, projectId);
        return (directory, $"/uploads/{ownerSegment}/{projectId}/");
    }

    private static void EnsureLegacyProjectDirectory(string owner, string projectId)
    {
        if (!string.Equals(owner, "snet", StringComparison.OrdinalIgnoreCase)) { return; }
        var legacy = Path.Combine(UploadsRoot, projectId);
        var directory = Path.Combine(UploadsRoot, UserStoragePath.Segment(owner), projectId);
        if (!Directory.Exists(legacy) || Directory.Exists(directory)) { return; }
        Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
        Directory.Move(legacy, directory);
    }

    private static string CacheKey(string owner, string projectId) => owner + "\n" + projectId;

    private static readonly JsonSerializerOptions TaskJsonOpts = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private static string SerializeTask(object task) => JsonSerializer.Serialize(task, TaskJsonOpts);
    private static AnnotationTask DeserializeTask(TaskData row)
    {
        try
        {
            return JsonSerializer.Deserialize<AnnotationTask>(row.dataJson, TaskJsonOpts)
                ?? throw new JsonException("The task payload is null.");
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new InvalidDataException($"Task row {row.id} at index {row.taskIndex} contains invalid JSON and was not loaded.", exception);
        }
    }
}
