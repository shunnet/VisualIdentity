using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Snet.Yolo.Tool.Services;

/// <summary>将各单类数据集的图片与标签按输入顺序导出。只写入新的目标，不在源目录内改写标注。</summary>
internal static class ToolDatasetWriter
{
    /// <summary>在目标卷暂存数据，全部文件和配置准备完成后才发布，任何同名目录或配置都不得被覆盖。</summary>
    internal static void Export(string destination, string images, string labels, IReadOnlyList<(string Name, string Path)> sources)
    {
        ValidateFolder(images);
        ValidateFolder(labels);
        if (images.Equals(labels, StringComparison.OrdinalIgnoreCase)) { throw new ArgumentException(labels); }
        var output = Path.GetFullPath(destination);
        var imagePath = Path.Combine(output, images);
        var labelPath = Path.Combine(output, labels);
        var config = Path.Combine(output, "config.yaml");
        foreach (var path in new[] { imagePath, labelPath, config })
        {
            if (Path.Exists(path)) { throw new IOException($"目标已存在 / Destination exists: {path}"); }
        }

        var names = new Dictionary<int, string>();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source.Name) || !unique.Add(source.Name.Trim()))
            {
                throw new InvalidDataException($"类别为空或重复 / Empty or duplicate class: {source.Name}");
            }
            if (!Directory.Exists(source.Path)) { throw new DirectoryNotFoundException(source.Path); }
            var relative = Path.GetRelativePath(source.Path, output);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new IOException($"目标不能位于源目录内 / Destination inside source: {output}");
            }
            names.Add(names.Count, source.Name.Trim());
        }

        var stage = Path.Combine(output, ".snet-export-" + Guid.NewGuid().ToString("N"));
        var stagedImages = Path.Combine(stage, images);
        var stagedLabels = Path.Combine(stage, labels);
        Directory.CreateDirectory(stage);
        try
        {
            Directory.CreateDirectory(stagedImages);
            Directory.CreateDirectory(stagedLabels);
            for (var index = 0; index < sources.Count; index++)
            {
                var root = sources[index].Path;
                var imageFiles = CollectFiles(root, images, ["jpg", "jpeg", "png", "bmp", "tif", "tiff", "webp"]);
                var labelFiles = CollectFiles(root, labels, ["txt"]);
                if (imageFiles.Count == 0 || labelFiles.Count == 0)
                {
                    throw new InvalidDataException($"缺少图片或标签 / Missing images or labels: {root}");
                }
                // 输出仍使用“类别下标_文件名”。重名图片会争用同一 TXT，必须拒绝而非静默覆盖。
                var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var image in imageFiles)
                {
                    if (!stems.Add(Path.GetFileNameWithoutExtension(image))) { throw new InvalidDataException($"图片重名 / Duplicate image: {image}"); }
                }
                foreach (var label in labelFiles)
                {
                    if (!stems.Contains(Path.GetFileNameWithoutExtension(label))) { throw new InvalidDataException($"标签缺少对应图片 / Unmatched label: {label}"); }
                    var target = Path.Combine(stagedLabels, index + "_" + Path.GetFileName(label));
                    File.Copy(label, target, overwrite: false);
                    ReplaceClassId(target, index);
                }
                foreach (var image in imageFiles)
                {
                    File.Copy(image, Path.Combine(stagedImages, index + "_" + Path.GetFileName(image)), overwrite: false);
                }
            }

            var stagedConfig = Path.Combine(stage, "config.yaml");
            WriteConfig(stagedConfig, output, images, names);
            Directory.Move(stagedImages, imagePath);
            try
            {
                Directory.Move(stagedLabels, labelPath);
                try { File.Move(stagedConfig, config); }
                catch { Directory.Move(labelPath, stagedLabels); throw; }
            }
            catch { Directory.Move(imagePath, stagedImages); throw; }
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    /// <summary>只允许一级目录名，禁止通配符、父级目录和系统规范化后含义不同的名称。</summary>
    private static void ValidateFolder(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(['/', '\\', '*', '?', ':']) >= 0)
        {
            throw new ArgumentException($"无效目录名 / Invalid folder name: {name}");
        }
    }

    /// <summary>支持 train/images 与 images/train 两种布局，不跟随目录链接或重复收集嵌套文件。</summary>
    internal static List<string> CollectFiles(string root, string folder, IEnumerable<string>? extensions)
    {
        ValidateFolder(folder);
        var types = extensions?.Select(e => "." + e.TrimStart('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        return Directory.EnumerateFiles(root, "*", options)
            .Where(file => types is not { Count: > 0 } || types.Contains(Path.GetExtension(file)))
            .Where(file => Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar).SkipLast(1).Contains(folder, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>只替换类别编号，保留坐标与分隔符。遇到不完整的标注应中止，不能混入旧类别。</summary>
    internal static void ReplaceClassId(string path, int classId)
    {
        var lines = File.ReadAllLines(path);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimStart();
            if (line.Length == 0) { continue; }
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 5 || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                || fields.Skip(1).Any(field => !double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value)))
            {
                throw new InvalidDataException($"标注格式错误 / Invalid label: {Path.GetFileName(path)} ({i + 1})");
            }
            lines[i] = classId.ToString(CultureInfo.InvariantCulture) + line[fields[0].Length..];
        }
        File.WriteAllLines(path, lines);
    }

    /// <summary>使用真实输出根目录及稳定下标生成配置，JSON 字符串兼容 YAML 双引号标量。</summary>
    internal static void WriteConfig(string file, string output, string images, IDictionary<int, string> names)
    {
        if (names.Count == 0) { throw new ArgumentException(nameof(names)); }
        var yaml = new StringBuilder();
        yaml.AppendLine($"path: {JsonSerializer.Serialize(output)}");
        yaml.AppendLine($"train: {JsonSerializer.Serialize(images)}");
        yaml.AppendLine($"val: {JsonSerializer.Serialize(images)}");
        yaml.AppendLine("test:");
        yaml.AppendLine("names:");
        foreach (var item in names.OrderBy(pair => pair.Key)) { yaml.AppendLine($"  {item.Key}: {JsonSerializer.Serialize(item.Value)}"); }
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(yaml.ToString());
    }
}
