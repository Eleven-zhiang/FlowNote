using System.IO;
using System.ComponentModel;

namespace FlowNote;

public sealed record LocalNote(string Name, string FullPath, DateTime Modified) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool chosen;
    public bool Chosen
    {
        get => chosen;
        set
        {
            if (chosen == value) return;
            chosen = value;
            PropertyChanged?.Invoke(this, new(nameof(Chosen)));
        }
    }
    public string Day => Modified.ToString("yyyy-MM-dd");
    public string Time => Modified.ToString("HH:mm");
}

public static class NoteOrganizer
{
    /// <summary>仅在用户选择目录时扫描普通 TXT 的元数据，不读取正文，也不跟随链接。</summary>
    public static LocalNote[] Scan(string folder, string? destination = null) => new DirectoryInfo(folder)
        .EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        })
        .Where(f => f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
        .Where(f => destination == null || !IsInLibrary(f.FullName, destination))
        .Select(f => new LocalNote(f.Name, f.FullName, f.LastWriteTime))
        .OrderByDescending(n => n.Modified)
        .ThenBy(n => n.FullPath, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    /// <summary>从父级目录扫描时排除当前笔记库，避免把正文和存储配置重复导入。</summary>
    public static bool IsInLibrary(string path, string destination)
    {
        var full = Path.GetFullPath(path);
        var notes = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        return full.StartsWith(notes + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.Equals(Path.Combine(Path.GetDirectoryName(notes)!, "storage.txt"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>在现有索引中按名称、路径或日期筛选，避免输入时重扫磁盘。</summary>
    public static IEnumerable<LocalNote> Filter(IEnumerable<LocalNote> notes, string query)
    {
        var key = query.Trim();
        return notes.Where(n => n.FullPath.Contains(key, StringComparison.OrdinalIgnoreCase)
            || n.Day.Contains(key, StringComparison.Ordinal));
    }
}
