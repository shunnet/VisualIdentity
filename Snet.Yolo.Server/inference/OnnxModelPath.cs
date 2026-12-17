namespace Snet.Yolo.Server.inference;

/// <summary>仅在进入 ONNX Runtime 的文件接口时转换长路径，保留应用层的路径和缓存键。</summary>
internal static class OnnxModelPath
{
    /// <summary>Windows 原生加载器对普通长路径可能返回 NoSuchFile。先规范化，再区分网络共享与盘符。</summary>
    internal static string ForRuntime(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        var fullPath = Path.GetFullPath(path);
        if (fullPath.Length < 260 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)
            || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            return fullPath;

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }
}
