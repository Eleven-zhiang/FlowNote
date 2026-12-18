using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace FlowNote;

public record Note(string Name, string Body);
public record Session(int Selected, Note[] Notes);
public record Entry(Guid Id, string Name, SourceFile? Source = null, bool Modified = false, string? FileName = null,
    SourceFile? ImportedFrom = null, CompletedRange[]? Completed = null, string Category = "", bool Pinned = false);
public record ImportResult(List<Entry> Added, int Skipped, List<string> Errors)
{
    public int Moved { get; set; }
    public List<string> Retained { get; } = [];
}
public record Library(int Selected, Entry[] Open, Entry[] Closed, Entry[] Trash);

public sealed class DraftStore(string folder, string? settingsFolder = null)
{
    public string Root => folder;
    public string NotesFolder => notes;
    public int RetainedFiles { get; private set; }
    private readonly string settingsRoot = settingsFolder ?? folder;
    private readonly string index = Path.Combine(folder, "library.json");
    private readonly string notes = Path.Combine(folder, "Notes");
    private string? committedIndex;
    private volatile Dictionary<Guid, Entry> saved = [];


    /// <summary>启动时读取持久化位置，已配置的磁盘不可用时禁止静默创建空库。</summary>
    public static DraftStore Configured(string home)
    {
        var config = Path.Combine(home, "storage.txt");
        string root;
        try { root = File.ReadAllText(config); }
        catch (DirectoryNotFoundException) { return new(home); }
        catch (FileNotFoundException) { return new(home); }
        if (!Path.IsPathFullyQualified(root) || !File.Exists(Path.Combine(root, "library.json")) ||
            !Directory.Exists(Path.Combine(root, "Notes")))
            throw new IOException($"笔记目录不可用，请恢复目录后重试。\n{root}\n位置配置：{config}");
        return new(root, home);
    }

    /// <summary>只在独占保存队列后迁移；先复制并验证全部在册笔记，再提交目录配置。</summary>
    public DraftStore Relocate(string destination, bool keepBackup = false)
    {
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("目标已存在，请选择其他位置。不会合并或覆盖已有笔记库。");

        var library = Load();
        var copied = new List<string>();
        var staging = destination + ".partial-" + Guid.NewGuid().ToString("N");
        var staged = new DraftStore(staging, settingsRoot) { saved = saved };
        Directory.CreateDirectory(Path.Combine(staging, "Notes"));
        // 空分类也属于笔记库，迁移时按原结构创建，不复制未登记的其他文件。
        foreach (var category in Categories()) staged.CreateCategory(category);
        foreach (var item in library.Open.Concat(library.Closed).Concat(library.Trash))
        {
            CopyVerified(BodyPath(item.Id), staged.BodyPath(item.Id));
            copied.Add(BodyPath(item.Id));
            foreach (var version in History(item.Id))
            {
                // 不处理恰好匹配通配符的用户备份，只迁移程序生成的时间戳版本。
                var stamp = Path.GetFileName(version).Split('.');
                if (stamp.Length != 3 || stamp[1].Length != 19 || !long.TryParse(stamp[1], out _)) continue;
                CopyVerified(version, Path.Combine(staging, "Notes", Path.GetFileName(version)));
                copied.Add(version);
            }
        }
        CopyVerified(index, staged.index);
        if (File.Exists(index + ".bak"))
        {
            CopyVerified(index + ".bak", staged.index + ".bak");
            copied.Add(index + ".bak");
        }
        copied.Add(index);
        staged.Load();
        // 先发布并切换配置，之前任一步失败都不会删除旧文件。
        Directory.Move(staging, destination);
        Commit(Path.Combine(settingsRoot, "storage.txt"), destination, Path.Combine(settingsRoot, "storage.txt.bak"));
        var moved = new DraftStore(destination, settingsRoot) { saved = staged.saved };
        if (!keepBackup)
        {
            // 配置已指向新库，此后清理失败仅提示保留，不能回退到部分清理的旧库。
            foreach (var source in copied)
            {
                try
                {
                    var target = Path.Combine(destination, Path.GetRelativePath(folder, source));
                    if (!RemoveVerifiedCopy(source, target)) moved.RetainedFiles++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    moved.RetainedFiles++;
                }
            }
        }
        return moved;
    }

    /// <summary>仅删除本次迁移清单内且内容仍一致的旧文件，拒绝链接、外部关联文件和并发写入。</summary>
    private bool RemoveVerifiedCopy(string source, string target)
    {
        if (saved.Values.Any(p => string.Equals(p.Source?.Path, source, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.ImportedFrom?.Path, source, StringComparison.OrdinalIgnoreCase))) return false;
        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(Path.GetDirectoryName(source)!).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint)) return false;
        using var original = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Delete);
        using var copy = File.OpenRead(target);
        if (!SHA256.HashData(original).SequenceEqual(SHA256.HashData(copy))) return false;
        File.Delete(source);
        return true;
    }

    /// <summary>逐文件验证字节内容，源文件缺失或复制不完整时中止切换。</summary>
    private static void CopyVerified(string source, string target)
    {
        File.Copy(source, target, false);
        using var before = File.OpenRead(source);
        using var after = File.OpenRead(target);
        if (!SHA256.HashData(before).SequenceEqual(SHA256.HashData(after)))
            throw new IOException("校验失败：" + source);
    }

    /// <summary>新版仅读索引；旧版首次迁移先落正文再发布索引，原会话保留不动。</summary>
    public Library Load()
    {
        Directory.CreateDirectory(notes);
        try
        {
            // 迁移可能立即替换索引，反序列化后必须先释放 Windows 文件句柄。
            Library? data;
            using (var stream = File.OpenRead(index))
                data = JsonSerializer.Deserialize<Library>(stream);
            if (data?.Open is not { Length: > 0 } || data.Selected < 0 || data.Selected >= data.Open.Length ||
                data.Closed is null || data.Trash is null)
                throw new InvalidDataException("笔记索引异常：" + index);
            var ids = new HashSet<Guid>();
            foreach (var item in data.Open.Concat(data.Closed).Concat(data.Trash))
                if (item?.Name is null || item.Id == Guid.Empty || !ids.Add(item.Id))
                    throw new InvalidDataException("笔记编号异常：" + index);
            var items = data.Open.Concat(data.Closed).Concat(data.Trash).ToArray();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                ValidateCategory(item.Category);
                if (item.FileName is not string file) continue;
                if (file != Path.GetFileName(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    !file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || !names.Add(Path.Combine(item.Category, file)))
                    throw new InvalidDataException("笔记文件名异常：" + file);
            }
            saved = items.ToDictionary(i => i.Id);
            // 首次升级仅迁移已有编号文件，缺失正文交给阅读界面提示。
            if (items.Any(i => i.FileName == null && File.Exists(BodyPath(i.Id))))
                Save(data, []);
            return data;
        }
        catch (FileNotFoundException) when (!File.Exists(index + ".bak"))
        {
            Session? old;
            try
            {
                using var stream = File.OpenRead(Path.Combine(folder, "session.json"));
                old = JsonSerializer.Deserialize<Session>(stream);
            }
            catch (FileNotFoundException) { old = new(0, [new("未命名", "")]); }
            if (old?.Notes is not { Length: > 0 } || old.Selected < 0 || old.Selected >= old.Notes.Length ||
                old.Notes.Any(n => n?.Name is null || n.Body is null))
                throw new InvalidDataException("旧版草稿格式异常，已停止迁移。");
            var entries = old.Notes.Select(n => new Entry(Guid.NewGuid(), n.Name)).ToArray();
            var library = new Library(old.Selected, entries, [], []);
            Save(library, entries.Select((e, i) => (e.Id, old.Notes[i].Body)).ToArray());
            return library;
        }
    }

    /// <summary>只在打开标签时读取对应正文，缺失时禁止用空内容替换。</summary>
    public string Read(Guid id) => File.ReadAllText(BodyPath(id));

    /// <summary>定位独立草稿时沿用正文存储路径，不按可变标题猜测文件名。</summary>
    public string BodyPath(Guid id)
    {
        var item = saved.GetValueOrDefault(id);
        return Path.Combine(notes, item?.Category ?? "", item?.FileName ?? $"{id:N}.txt");
    }

    /// <summary>分类仅对应 Notes 的一级普通目录，空字符串表示未分类。</summary>
    private void ValidateCategory(string category)
    {
        if (category == "") return;
        if (string.IsNullOrWhiteSpace(category) || category != category.Trim() || category.EndsWith('.') ||
            category.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            System.Text.RegularExpressions.Regex.IsMatch(category, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new InvalidDataException("请输入有效的文件夹名称。");
        var path = Path.Combine(notes, category);
        if (Directory.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("不能将目录链接用作笔记分类。");
    }

    /// <summary>以实际文件夹为准显示空分类，排除链接及系统目录。</summary>
    public string[] Categories() => new DirectoryInfo(notes).EnumerateDirectories("*", new EnumerationOptions
    {
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden
    }).Select(d => d.Name).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

    /// <summary>明确新建一级分类，禁止覆盖现有同名文件或目录。</summary>
    public void CreateCategory(string name)
    {
        ValidateCategory(name);
        var path = Path.Combine(notes, name);
        if (name.Length == 0 || File.Exists(path) || Directory.Exists(path))
            throw new IOException("分类名称为空或已存在，请换一个名称。");
        Directory.CreateDirectory(path);
    }

    /// <summary>先确认来源与目标都在库中，再移动正文并提交分类索引；提交失败时移回原位。</summary>
    public Entry MoveNote(Guid id, string category)
    {
        ValidateCategory(category);
        var library = Load();
        var item = library.Open.Concat(library.Closed).Single(p => p.Id == id);
        if (string.Equals(item.Category, category, StringComparison.OrdinalIgnoreCase)) return item;
        var from = BodyPath(id);
        var target = Path.Combine(notes, category);
        if (!Directory.Exists(target) || File.GetAttributes(from).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("目标分类不存在或来源不是普通文件。");
        var reserved = ReservedNames();
        var file = Allocate(item.Name, reserved, category);
        var to = Path.Combine(target, file);
        var moved = item with { Category = category, FileName = file };
        var updated = library with
        {
            Open = library.Open.Select(p => p.Id == id ? moved : p).ToArray(),
            Closed = library.Closed.Select(p => p.Id == id ? moved : p).ToArray()
        };
        var json = JsonSerializer.Serialize(updated);
        File.Move(from, to, false);
        try { Commit(index, json, index + ".bak"); }
        catch
        {
            File.Move(to, from, false);
            throw;
        }
        committedIndex = json;
        saved = updated.Open.Concat(updated.Closed).Concat(updated.Trash).ToDictionary(p => p.Id);
        return moved;
    }

    /// <summary>文件名在所属目录内唯一，不同分类可拥有相同的笔记标题。</summary>
    private HashSet<string> ReservedNames() => saved.Values.Select(p =>
        Path.Combine(p.Category, p.FileName ?? $"{p.Id:N}.txt")).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>用标题生成 Windows 可用文件名，重名及库外已有文件一律避让。</summary>
    private string Allocate(string title, HashSet<string> reserved, string category = "")
    {
        var stem = title.Trim().TrimEnd('.', ' ');
        if (stem.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4].TrimEnd('.', ' ');
        foreach (var c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
        if (stem.Length == 0) stem = "未命名";
        if (stem.Length > 160) stem = stem[..(char.IsHighSurrogate(stem[159]) ? 159 : 160)];
        if (System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)) stem = "_" + stem;
        for (int n = 1; ; n++)
        {
            var name = n == 1 ? stem + ".txt" : $"{stem} ({n}).txt";
            var relative = Path.Combine(category, name);
            var path = Path.Combine(notes, relative);
            if (reserved.Add(relative) && !File.Exists(path) && !Directory.Exists(path)) return name;
        }
    }

    /// <summary>列出指定笔记最近的历史正文，按备份时间倒序。</summary>
    public string[] History(Guid id) => Directory.GetFiles(notes, $"{id:N}.*.bak").OrderDescending().ToArray();

    /// <summary>独占保存队列后逐个读取勾选文件，来源指纹仅用于去重，不允许写回原件。</summary>
    public async Task<ImportResult> ImportSelectedAsync(IEnumerable<string> paths, bool keepOriginal = false)
    {
        var library = Load();
        var known = library.Open.Concat(library.Closed).Concat(library.Trash)
            .Where(p => p.ImportedFrom != null && File.Exists(BodyPath(p.Id)))
            .Select(p => p.ImportedFrom!.Path + "|" + p.ImportedFrom.Hash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new ImportResult([], 0, []);
        var reserved = ReservedNames();
        int skipped = 0;
        foreach (var path in paths)
        {
            try
            {
                if (!Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
                    NoteOrganizer.IsInLibrary(path, notes) ||
                    (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    skipped++;
                    continue;
                }
                var (source, _) = await SourceFile.Open(path).ConfigureAwait(false);
                var fingerprint = source.Path + "|" + source.Hash;
                if (known.Contains(fingerprint))
                {
                    skipped++;
                    continue;
                }
                var fileName = Allocate(Path.GetFileName(path), reserved);
                var entry = new Entry(Guid.NewGuid(), Path.GetFileNameWithoutExtension(fileName),
                    FileName: fileName, ImportedFrom: source);
                // 单文件先写临时文件，磁盘不足等情况不留下半份可见的 TXT。
                var temp = Path.Combine(notes, $"{entry.Id:N}.import");
                try
                {
                    // 保留原始编码与换行，校验依据是读取时的原始字节，而非转换后的文本。
                    using (var input = File.OpenRead(source.Path))
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite))
                    {
                        await input.CopyToAsync(output).ConfigureAwait(false);
                        output.Flush(true);
                        output.Position = 0;
                        if (Convert.ToHexString(SHA256.HashData(output)) != source.Hash)
                            throw new IOException("源文件在导入时发生变化，请重新选择。");
                    }
                    File.Move(temp, Path.Combine(notes, fileName), false);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                result.Added.Add(entry);
                known.Add(fingerprint);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
            {
                result.Errors.Add($"{Path.GetFileName(path)} · {ex.Message}");
            }
        }
        if (result.Added.Count > 0)
        {
            // 正文已逐个落盘，一次发布索引，避免整批文件正文同时驻留内存。
            var updated = library with { Open = [.. library.Open, .. result.Added], Selected = library.Open.Length };
            var json = JsonSerializer.Serialize(updated);
            Commit(index, json, index + ".bak");
            committedIndex = json;
            saved = updated.Open.Concat(updated.Closed).Concat(updated.Trash).ToDictionary(p => p.Id);
            // 索引未发布前绝不删除原件。已关联的文件保留，防止其他标签失去写回目标。
            if (!keepOriginal)
            {
                foreach (var entry in result.Added)
                {
                    var source = entry.ImportedFrom!;
                    try
                    {
                        if (saved.Values.Any(p => string.Equals(p.Source?.Path, source.Path, StringComparison.OrdinalIgnoreCase)))
                            throw new IOException("已有笔记关联此文件");
                        RemoveImportedOriginal(source, BodyPath(entry.Id));
                        result.Moved++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        result.Retained.Add($"{entry.Name} · 未移除原件：{ex.Message}");
                    }
                }
            }
        }
        return result with { Skipped = skipped };
    }

    /// <summary>移除前同时锁定并复核两个文件，任一文件变化、被占用或变成链接均保留原件。</summary>
    private static void RemoveImportedOriginal(SourceFile source, string target)
    {
        if ((File.GetAttributes(source.Path) & (FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden)) != 0 ||
            File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("文件属性已变化");
        using var original = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Delete);
        using var copy = File.OpenRead(target);
        if (Convert.ToHexString(SHA256.HashData(original)) != source.Hash ||
            Convert.ToHexString(SHA256.HashData(copy)) != source.Hash)
            throw new IOException("文件校验不一致");
        File.Delete(source.Path);
    }

    /// <summary>先保存合并正文，再通过一次索引替换发布新笔记和回收状态，不删除来源正文。</summary>
    public Entry SaveMerge(string title, MergedNote result, Guid[] recycle)
    {
        var library = Load();
        var ids = recycle.ToHashSet();
        var originals = library.Open.Concat(library.Closed).Where(p => ids.Contains(p.Id)).ToArray();
        if (originals.Length != ids.Count) throw new InvalidOperationException("所选笔记已变化，请重新选择。");
        var merged = new Entry(Guid.NewGuid(), title, Completed: result.Marks);
        var open = library.Open.Where(p => !ids.Contains(p.Id)).Append(merged).ToArray();
        var next = new Library(open.Length - 1, open, library.Closed.Where(p => !ids.Contains(p.Id)).ToArray(),
            [.. originals, .. library.Trash]);
        Save(next, [(merged.Id, result.Text)]);
        return merged;
    }

    /// <summary>永久删除已确认路径的库内笔记；先暂存文件再更新索引，提交失败恢复原位。</summary>
    public (Library State, List<string> Remaining) DeleteNote(Guid id, string confirmedPath)
    {
        var state = Load();
        if (!saved.TryGetValue(id, out var entry) || entry.FileName == null ||
            !string.Equals(BodyPath(id), confirmedPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("笔记位置已变化，请重新确认。");
        ValidateCategory(entry.Category);
        if (File.GetAttributes(notes).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("笔记目录为链接，已停止删除。");
        var open = state.Open.Where(p => p.Id != id).ToList();
        var changes = new List<(Guid, string)>();
        if (open.Count == 0)
        {
            var blank = new Entry(Guid.NewGuid(), "未命名");
            open.Add(blank);
            changes.Add((blank.Id, ""));
        }
        int selected = open.FindIndex(p => p.Id == state.Open[state.Selected].Id);
        var next = new Library(selected < 0 ? Math.Min(state.Selected, open.Count - 1) : selected,
            open.ToArray(), state.Closed.Where(p => p.Id != id).ToArray(), state.Trash.Where(p => p.Id != id).ToArray());
        // 仅识别本应用生成的时间戳版本，不按笔记标题或通配符批量删除。
        var files = History(id).Where(path =>
        {
            var parts = Path.GetFileName(path).Split('.');
            return parts.Length == 3 && parts[1].Length == 19 && long.TryParse(parts[1], out _);
        }).Prepend(BodyPath(id)).ToArray();
        var staged = new List<(string Original, string Temp)>();
        try
        {
            foreach (var path in files)
            {
                if (!File.Exists(path)) continue;
                if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0)
                    throw new IOException("无法删除链接或只读文件：" + path);
                var temp = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.deleting");
                File.Move(path, temp, false);
                staged.Add((path, temp));
            }
            Save(next, changes.ToArray());
        }
        catch
        {
            foreach (var pair in staged) File.Move(pair.Temp, pair.Original, false);
            throw;
        }
        var remaining = new List<string>();
        foreach (var pair in staged)
        {
            try { File.Delete(pair.Temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                remaining.Add(pair.Temp);
            }
        }
        return (next, remaining);
    }

    /// <summary>只替换已编辑的正文，保留最近五份历史；切换标签仅提交索引。</summary>
    public void Save(Library data, (Guid Id, string Body)[] changes)
    {
        var items = data.Open.Concat(data.Closed).Concat(data.Trash).ToArray();
        var reserved = ReservedNames();
        var next = new Dictionary<Guid, Entry>();
        var renamed = new List<(string From, string To)>();
        var edits = changes.ToDictionary(c => c.Id, c => c.Body);
        foreach (var item in items)
        {
            var prior = saved.GetValueOrDefault(item.Id);
            if (prior != null && prior.Category != item.Category)
                throw new IOException("分类已变更，请重新加载笔记库。");
            if (prior == null || prior.Name != item.Name || edits.ContainsKey(item.Id)) ValidateCategory(item.Category);
            var oldPath = BodyPath(item.Id);
            var name = prior?.FileName;
            if (name == null || prior!.Name != item.Name)
            {
                if (prior != null && !File.Exists(oldPath) && !edits.ContainsKey(item.Id))
                {
                    next.Add(item.Id, prior);
                    continue;
                }
                name = Allocate(item.Name, reserved, item.Category);
            }
            var path = Path.Combine(notes, item.Category, name);
            next.Add(item.Id, item with { FileName = name });
            // 先写旧路径的最新内容并保留历史，再复制到新名，索引提交前原件始终可用。
            var writePath = prior == null ? path : oldPath;
            if (edits.TryGetValue(item.Id, out var body) && (!File.Exists(writePath) || File.ReadAllText(writePath) != body))
            {
                if (prior == null)
                {
                    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    using var writer = new StreamWriter(output);
                    writer.Write(body);
                }
                else
                {
                    Commit(writePath, body, Path.Combine(notes, $"{item.Id:N}.{DateTime.UtcNow.Ticks:D19}.bak"));
                    foreach (var backup in History(item.Id).Skip(5))
                    {
                        try { File.Delete(backup); }
                        catch (IOException) { /* 备份被占用时稍后清理。 */ }
                        catch (UnauthorizedAccessException) { /* 清理失败不阻断保存。 */ }
                    }
                }
            }
            if (prior != null && oldPath != path)
            {
                CopyVerified(oldPath, path);
                renamed.Add((oldPath, path));
            }
        }
        var updated = new Library(data.Selected, data.Open.Select(p => next[p.Id]).ToArray(),
            data.Closed.Select(p => next[p.Id]).ToArray(), data.Trash.Select(p => next[p.Id]).ToArray());
        var json = JsonSerializer.Serialize(updated);
        if (json != committedIndex || !File.Exists(index)) Commit(index, json, index + ".bak");
        committedIndex = json;
        saved = next;
        // 仅收回内容仍与新文件相同的旧库文件；外部修改或占用时保留原件。
        foreach (var (from, to) in renamed)
        {
            try
            {
                using var oldFile = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var newFile = File.OpenRead(to);
                if (SHA256.HashData(oldFile).SequenceEqual(SHA256.HashData(newFile))) File.Delete(from);
            }
            catch (IOException) { /* 已保存新文件，旧副本无法清理时不影响读取。 */ }
            catch (UnauthorizedAccessException) { /* 无删除权限时保留旧副本。 */ }
        }
    }

    /// <summary>同目录临时文件刷新后原子替换，失败保留上次成功版本。</summary>
    private static void Commit(string path, string text, string backup)
    {
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
        {
            using var writer = new StreamWriter(stream);
            writer.Write(text);
            writer.Flush();
            stream.Flush(true);
        }
        if (File.Exists(path)) File.Replace(temp, path, backup);
        else File.Move(temp, path);
    }
}
