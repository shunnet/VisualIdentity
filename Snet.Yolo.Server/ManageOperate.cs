using Snet.Core.extend;
using Snet.DB;
using Snet.Model.data;
using Snet.Utility;
using Snet.Yolo.Server.anomalib;
using Snet.Yolo.Server.handler;
using Snet.Yolo.Server.@interface;
using Snet.Yolo.Server.models.data;
using Snet.Yolo.Server.models.@enum;

namespace Snet.Yolo.Server
{
    /// <summary>
    /// ONNX 模型管理操作类，基于 SQLite 实现模型文件的增删改查管理。
    /// </summary>
    public class ManageOperate : CoreUnify<ManageOperate, string>, IManage, IDisposable, IAsyncDisposable
    {
        /// <summary>
        /// 无参构造函数
        /// </summary>
        public ManageOperate() : this(PublicHandler.DefaultSN) { }

        /// <summary>
        /// 管理操作<br/>
        /// 有参构造函数
        /// </summary>
        /// <param name="data">基础数据</param>
        public ManageOperate(string data) : base(data) { }

        /// <inheritdoc/>
        protected override string CN => "轻量级数据库";

        /// <inheritdoc/>
        protected override string CD => "一个轻量级、嵌入式的关系型数据库";

        /// <summary>
        /// 初始化状态
        /// </summary>
        private OperateResult? _initResult = null;
        private readonly SemaphoreSlim _initLock = new(1, 1);
        private int _disposeState;

        /// <summary>各实例共享同一 SQLite 模型表。串行执行显式删除，避免另一请求在文件暂存期间删除登记。</summary>
        private static readonly SemaphoreSlim DeleteGate = new(1, 1);

        /// <summary>
        /// 数据库路径
        /// </summary>
        private readonly string DbPath = Path.Combine(PublicHandler.DefaultPath, "db");

        /// <summary>
        /// 数据库操作对象
        /// </summary>
        private DBOperate operate => DBOperate.Instance(new DBData.Basics
        {
            SN = PublicHandler.DefaultSN,
            ConnectStr = $"Data Source={Path.Combine(DbPath, PublicHandler.DefaultDBName)}",
            DBType = DBData.DBType.SQLite,
            HandlerType = DBData.DBHandlerType.Default
        });

        /// <summary>
        /// 初始化
        /// </summary>
        private async Task<OperateResult> InitAsync(CancellationToken token = default)
        {
            if (_initResult is not null) { return _initResult; }
            await _initLock.WaitAsync(token);
            try
            {
                if (_initResult is not null) { return _initResult; }
                if (!Directory.Exists(DbPath))
                {
                    Directory.CreateDirectory(DbPath);
                }
                var _st = await operate.GetStatusAsync(token);
                if (!_st.Status) { await operate.OnAsync(token); }
                if (!(await operate.ExistAsync<OnnxData>(token)).Status)
                {
                    await operate.CreateAsync<OnnxData>(token);
                }
                await EnsureModelColumnsAsync(token);
                _initResult = OperateResult.CreateSuccessResult("ok");
                return _initResult;
            }
            catch (Exception ex)
            {
                return OperateResult.CreateFailureResult(ex.Message);
            }
            finally { _initLock.Release(); }
        }

        /// <inheritdoc/>
        public Task<OperateResult> AddAsync(string file, string describe, OnnxType onnxType, CancellationToken token = default)
            => AddAsync("snet", file, describe, onnxType, token);

        /// <summary>为指定用户添加模型。</summary>
        public Task<OperateResult> AddAsync(string owner, string file, string describe, OnnxType onnxType, CancellationToken token = default)
            => AddCoreAsync(owner, file, describe, onnxType, token, null);

        /// <summary>登记模型文件和可选的验证显示名称。</summary>
        private async Task<OperateResult> AddCoreAsync(string owner, string file, string describe, OnnxType onnxType, CancellationToken token, string? validationName)
        {
            var init = await InitAsync(token);
            if (!init.Status) return init;

            string path = Path.GetDirectoryName(file) ?? string.Empty;
            string name = Path.GetFileName(file);

            OperateResult result = await operate.QueryAsync<OnnxData>(c => c.owner == owner && c.path == path && c.name == name, token);
            if (!result.Status)
            {
                return await operate.InsertAsync<OnnxData>(new OnnxData
                {
                    owner = owner,
                    size = new FileInfo(file).Length.GetFileSize(),
                    path = path,
                    name = name,
                    validationName = validationName,
                    onnxType = onnxType,
                    describe = describe
                }, token);
            }
            return OperateResult.CreateFailureResult($"{name}文件已存在");
        }

        /// <summary>保存并登记指定用户上传的 ONNX 文件；失败时清理新文件。</summary>
        /// <param name="owner">模型所属用户。</param>
        /// <param name="source">仅读取的源模型流，训练产物由调用方保留。</param>
        /// <param name="fileName">模型原始名称。</param>
        /// <param name="description">模型说明。</param>
        /// <param name="type">识别任务类型。</param>
        /// <param name="normalizeMetadata">可选的已导入副本元数据调整。</param>
        /// <param name="token">取消令牌。</param>
        /// <param name="trainedAtUtc">训练完成时间；为空表示普通上传。</param>
        /// <param name="validationName">验证列表显示的工程名或用户填写的模型名。</param>
        public async Task<OperateResult> ImportAsync(string owner, Stream source, string fileName, string description, OnnxType type, Action<string>? normalizeMetadata = null, CancellationToken token = default, DateTime? trainedAtUtc = null, string? validationName = null)
            => (await ImportWithFileNameAsync(owner, source, fileName, description, type, normalizeMetadata, token, trainedAtUtc, validationName)).Result;

        /// <summary>导入模型并返回该次注册的托管文件名，供验证页精确选中模型。</summary>
        public async Task<(OperateResult Result, string? FileName)> ImportWithFileNameAsync(string owner, Stream source, string fileName, string description, OnnxType type, Action<string>? normalizeMetadata = null, CancellationToken token = default, DateTime? trainedAtUtc = null, string? validationName = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner);
            ArgumentNullException.ThrowIfNull(source);
            var directory = Path.Combine(PublicHandler.DefaultPath, "onnxs", OwnerStoragePath.Segment(owner));
            Directory.CreateDirectory(directory);
            var name = Path.GetFileNameWithoutExtension(fileName ?? "model").Replace("..", "").Replace("/", "").Replace("\\", "");
            name += "_" + Guid.NewGuid().ToString("N")[..8];
            if (trainedAtUtc is DateTime time) { name = models.TrainingModelName.Append(name, time); }
            var path = Path.Combine(directory, name + ".onnx");
            // CreateNew 可能因重名失败。仅在本次请求确实创建了文件时才拥有清理权。
            var created = false;
            try
            {
                await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    created = true;
                    await source.CopyToAsync(file, token);
                }
                normalizeMetadata?.Invoke(path);
                var result = await AddCoreAsync(owner, path, description, type, token, validationName);
                if (!result.Status) { File.Delete(path); }
                return (result, result.Status ? Path.GetFileName(path) : null);
            }
            catch
            {
                if (created) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                throw;
            }
        }

        /// <inheritdoc/>
        public Task<OperateResult> UpdateAsync(int index, string describe, OnnxType? onnxType = null, CancellationToken token = default)
            => UpdateAsync("snet", index, describe, onnxType, token);

        /// <summary>更新指定用户的模型。</summary>
        public async Task<OperateResult> UpdateAsync(string owner, int index, string describe, OnnxType? onnxType = null, CancellationToken token = default)
        {
            var init = await InitAsync(token);
            if (!init.Status) return init;

            OperateResult result = await operate.QueryAsync<OnnxData>(c => c.owner == owner && c.index == index, token);
            if (result != null && result.GetDetails(out List<OnnxData>? resultDatas) && resultDatas is { Count: > 0 })
            {
                OnnxData onnxData = resultDatas[0];
                if (!describe.IsNullOrWhiteSpace())
                {
                    onnxData.describe = describe;
                }
                if (onnxType != null)
                {
                    onnxData.onnxType = onnxType;
                }
                onnxData.updateTime = DateTime.Now;
                return await operate.UpdateAsync<OnnxData>(onnxData, u => new { u.describe, u.onnxType, u.updateTime }, c => c.owner == owner && c.index == index, token);
            }
            return result ?? OperateResult.CreateFailureResult("模型不存在");
        }

        /// <inheritdoc/>
        public Task<OperateResult> DeleteAsync(int index, bool deleteFile = true, CancellationToken token = default)
            => DeleteAsync("snet", index, deleteFile, token);

        /// <summary>删除指定用户的模型。</summary>
        public async Task<OperateResult> DeleteAsync(string owner, int index, bool deleteFile = true, CancellationToken token = default)
        {
            var init = await InitAsync(token);
            if (!init.Status) return init;
            await DeleteGate.WaitAsync(token).ConfigureAwait(false);
            try { return await DeleteCoreAsync(owner, index, deleteFile, token).ConfigureAwait(false); }
            finally { DeleteGate.Release(); }
        }

        /// <summary>在删除锁内查询登记、暂存文件并提交或回滚，等待中的删除请求必须重新读取最新记录。</summary>
        private async Task<OperateResult> DeleteCoreAsync(string owner, int index, bool deleteFile, CancellationToken token)
        {
            string? originalPath = null;
            string? stagedPath = null;
            if (deleteFile)
            {
                OperateResult result = await operate.QueryAsync<OnnxData>(c => c.owner == owner && c.index == index, token);
                if (result.GetDetails(out List<OnnxData>? onnxData) && onnxData is { Count: > 0 })
                {
                    originalPath = Path.Combine(onnxData[0].path ?? string.Empty, onnxData[0].name ?? string.Empty);
                    if (File.Exists(originalPath))
                    {
                        stagedPath = originalPath + ".deleting-" + Guid.NewGuid().ToString("N");
                        File.Move(originalPath, stagedPath);
                    }
                }
                else
                {
                    return result;
                }
            }
            // 文件已暂存。数据库返回失败、取消或抛出异常时均恢复原路径。
            var committed = false;
            try
            {
                token.ThrowIfCancellationRequested();
                var deleted = await operate.DeleteAsync<OnnxData>(c => c.owner == owner && c.index == index, token);
                committed = deleted.Status;
                return deleted;
            }
            finally
            {
                if (stagedPath is not null && originalPath is not null)
                {
                    if (committed)
                    {
                        // 数据库已提交，清理暂存文件失败时不可将已删除的模型重新暴露给调用者。
                        try { File.Delete(stagedPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                    else { File.Move(stagedPath, originalPath); }
                }
            }
        }

        /// <inheritdoc/>
        [Obsolete("Use QueryAsync(owner, index, token) to enforce tenant isolation.")]
        public Task<OperateResult> QueryAsync(int index, CancellationToken token = default)
            => QueryAsync("snet", index, token);

        /// <summary>初始化模型表并执行兼容迁移。</summary>
        public Task<OperateResult> InitializeAsync(CancellationToken token = default) => InitAsync(token);

        /// <summary>查询指定用户的模型。</summary>
        public async Task<OperateResult> QueryAsync(string owner, int index, CancellationToken token = default)
        {
            var init = await InitAsync(token);
            if (!init.Status) return init;
            return await operate.QueryAsync<OnnxData>(c => c.owner == owner && c.index == index, token);
        }

        /// <inheritdoc/>
        public async Task<OperateResult> QueryAsync(CancellationToken token = default)
        {
            var init = await InitAsync(token);
            if (!init.Status) return init;

            return await operate.QueryAsync<OnnxData>(token: token);
        }

        /// <summary>查询指定用户的全部模型。</summary>
        public async Task<OperateResult> QueryByOwnerAsync(string owner, CancellationToken token = default)
        {
            var init = await InitAsync(token);
            if (!init.Status) return init;
            return await operate.QueryAsync<OnnxData>(c => c.owner == owner, token);
        }

        /// <summary>只列出指定用户当前可用的模型。暂存删除、挂载中断等情况也会造成文件暂时不可见，读取列表不得删除登记。</summary>
        public async Task<IReadOnlyList<OnnxData>> ListAvailableByOwnerAsync(string owner, CancellationToken token = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner);
            var result = await QueryByOwnerAsync(owner, token);
            if (!result.GetDetails(out List<OnnxData>? rows) || rows is null) { return []; }
            var available = new List<OnnxData>();
            foreach (var model in rows)
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(Path.Combine(model.path ?? "", model.name ?? ""))) { available.Add(model); }
            }
            return available;
        }

        /// <summary>为已有模型数据库补齐所有者及可选显示名称字段。</summary>
        private async Task EnsureModelColumnsAsync(CancellationToken token)
        {
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(DbPath, PublicHandler.DefaultDBName)}");
            await connection.OpenAsync(token);
            await using var info = connection.CreateCommand();
            info.CommandText = "PRAGMA table_info([OnnxData])";
            await using var reader = await info.ExecuteReaderAsync(token);
            var hasOwner = false;
            var hasValidationName = false;
            while (await reader.ReadAsync(token))
            {
                var column = reader.GetString(1);
                hasOwner |= string.Equals(column, "owner", StringComparison.OrdinalIgnoreCase);
                hasValidationName |= string.Equals(column, "validationName", StringComparison.OrdinalIgnoreCase);
            }
            await reader.DisposeAsync();
            if (!hasOwner)
            {
                await using var alter = connection.CreateCommand();
                alter.CommandText = "ALTER TABLE [OnnxData] ADD COLUMN [owner] TEXT NOT NULL DEFAULT 'snet'";
                await alter.ExecuteNonQueryAsync(token);
            }
            if (!hasValidationName)
            {
                await using var alter = connection.CreateCommand();
                alter.CommandText = "ALTER TABLE [OnnxData] ADD COLUMN [validationName] TEXT";
                await alter.ExecuteNonQueryAsync(token);
            }
            await using var backfill = connection.CreateCommand();
            backfill.CommandText = "UPDATE [OnnxData] SET [owner] = 'snet' WHERE [owner] IS NULL OR TRIM([owner]) = ''";
            await backfill.ExecuteNonQueryAsync(token);
            await using var index = connection.CreateCommand();
            index.CommandText = "CREATE INDEX IF NOT EXISTS [IX_OnnxData_owner] ON [OnnxData] ([owner])";
            await index.ExecuteNonQueryAsync(token);
        }

        /// <inheritdoc/>
        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0) { return; }
            operate.Dispose();
            base.Dispose();
            _initLock.Dispose();
        }

        /// <inheritdoc/>
        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0) { return; }
            await operate.DisposeAsync();
            await base.DisposeAsync();
            _initLock.Dispose();
        }
    }
}
