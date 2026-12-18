
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlowNote;

internal sealed record ExtensionManifest(int Protocol, string Id, string Name, string Version, string Description,
    string Executable, string Title, string Hint, string Source, string Default, string[] Columns,
    string? ItemPattern, bool SignedColors = false);

internal sealed record ExtensionDefinition(ExtensionManifest Manifest, string Folder)
{
    public string Id => Manifest.Id;
}

internal sealed record ExtensionSettings(string[] Enabled, bool PauseInBackground = true, bool PauseInTray = true);

internal sealed class ExtensionManager(string root, string settingsRoot)
{
    private readonly string stateFile = Path.Combine(settingsRoot, "extensions.json");

    /// <summary>读取启用列表和暂停偏好，首次使用或配置损坏时关闭所有扩展。</summary>
    public ExtensionSettings ReadSettings()
    {
        try
        {
            return JsonSerializer.Deserialize<ExtensionSettings>(ReadSmallText(stateFile)) is { Enabled: not null } settings
                ? settings : new([]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new([]);
        }
    }

    /// <summary>先提交到磁盘，提交成功后界面才应用新设置。</summary>
    public void SaveSettings(ExtensionSettings settings)
    {
        Directory.CreateDirectory(settingsRoot);
        File.WriteAllText(stateFile + ".tmp", JsonSerializer.Serialize(settings));
        File.Move(stateFile + ".tmp", stateFile, true);
    }

    /// <summary>按需枚举可运行的扩展，隔离损坏或缺少程序文件的包。</summary>
    public ExtensionDefinition[] Discover()
    {
        if (!Directory.Exists(root)) return [];
        RequireRegular(root);
        var result = new List<ExtensionDefinition>();
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            if (Path.GetFileName(folder).StartsWith('.')) continue;
            try
            {
                var extension = ReadPackage(folder);
                if (Path.GetFileName(folder).Equals(extension.Id, StringComparison.OrdinalIgnoreCase))
                    result.Add(extension);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        }
        return result.OrderBy(extension => extension.Manifest.Name, StringComparer.CurrentCulture).ToArray();
    }

    /// <summary>检查协议、标识、列配置和入口，入口必须是包根目录内的普通 EXE 文件。</summary>
    public static ExtensionDefinition ReadPackage(string folder)
    {
        folder = Path.GetFullPath(folder);
        RequireRegular(folder);
        var manifest = JsonSerializer.Deserialize<ExtensionManifest>(ReadSmallText(Path.Combine(folder, "extension.json")));
        if (manifest is not { Protocol: 1, Id: { Length: > 0 and <= 50 }, Name: { Length: > 0 and <= 70 },
            Title: { Length: > 0 and <= 70 }, Default: { Length: <= 320 }, Columns: { Length: > 0 and <= 8 },
            Executable: { Length: > 4 and <= 100 } } ||
            !Regex.IsMatch(manifest.Id, @"\A[a-z][a-z0-9-]*\z", RegexOptions.CultureInvariant) ||
            !Version.TryParse(manifest.Version, out _) ||
            !Regex.IsMatch(manifest.Executable, @"\A[A-Za-z0-9_.-]+\.exe\z", RegexOptions.IgnoreCase) ||
            manifest.Columns.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 50))
            throw new IOException("扩展清单无效，或当前版本不支持此扩展协议。");
        if (manifest.ItemPattern != null)
            _ = new Regex(manifest.ItemPattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
        var entry = Path.Combine(folder, manifest.Executable);
        RequireRegular(entry);
        if (!File.Exists(entry)) throw new IOException("扩展包缺少入口程序。");
        return new(manifest, folder);
    }

    /// <summary>复制到同盘暂存目录，完整校验后发布。替换失败时恢复原目录。</summary>
    public void Install(ExtensionDefinition source, bool update)
    {
        Directory.CreateDirectory(root);
        RequireRegular(root);
        var target = Path.Combine(root, source.Id);
        if (root.StartsWith(Path.TrimEndingDirectorySeparator(source.Folder) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) || root.Equals(source.Folder, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择独立的扩展包文件夹。");
        if (Directory.Exists(target) != update) throw new IOException("安装状态已变化，请刷新后重试。");
        if (update) RequireRegular(target);
        var staging = Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(root, ".backup-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyPackage(source.Folder, staging);
            if (ReadPackage(staging).Manifest.Id != source.Id) throw new IOException("扩展包在复制时发生变化。");
            if (update) Directory.Move(target, backup);
            try { Directory.Move(staging, target); }
            catch
            {
                if (update) Directory.Move(backup, target);
                throw;
            }
        }
        finally
        {
            TryClean(staging);
            if (Directory.Exists(target)) TryClean(backup);
        }
    }

    /// <summary>先移出发现目录，再清理文件。用户配置独立保留以便日后重装。</summary>
    public void Uninstall(ExtensionDefinition definition)
    {
        RequireRegular(root);
        var target = Path.Combine(root, definition.Id);
        RequireRegular(target);
        var staging = Path.Combine(root, ".remove-" + Guid.NewGuid().ToString("N"));
        Directory.Move(target, staging);
        Directory.Delete(staging, true);
    }

    /// <summary>配置和程序分开保存，升级时保留各扩展自己的偏好。</summary>
    public string OptionsFile(string id) => Path.Combine(settingsRoot, "ExtensionSettings", id + ".json");

    /// <summary>限制清单和配置体积，避免异常文件占用界面内存。</summary>
    internal static string ReadSmallText(string path)
    {
        RequireRegular(path);
        using var file = File.OpenRead(path);
        if (file.Length > 64 * 1024) throw new IOException("扩展配置文件过大。");
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    /// <summary>拒绝文件和目录联接，避免复制和清理越过扩展包边界。</summary>
    private static void RequireRegular(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("扩展包和配置不支持符号链接或目录联接。");
    }

    /// <summary>按层复制普通文件，拒绝链接，不执行包中的任何文件。</summary>
    private static void CopyPackage(string source, string target, int depth = 0)
    {
        if (depth >= 16) throw new IOException("扩展包目录过深。");
        RequireRegular(source);
        Directory.CreateDirectory(target);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            RequireRegular(entry);
            var destination = Path.Combine(target, Path.GetFileName(entry));
            if (Directory.Exists(entry)) CopyPackage(entry, destination, depth + 1);
            else File.Copy(entry, destination);
        }
    }

    /// <summary>只清理已移出发现目录的暂存包，遇到系统占用时保留现场。</summary>
    private static void TryClean(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
