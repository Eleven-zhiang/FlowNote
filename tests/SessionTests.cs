using FlowNote;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using Xunit;

public sealed class SessionTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());

    /// <summary>删除分类中指定的同名笔记及版本，索引失败时回滚，保留其他记录和外部文件。</summary>
    [Fact]
    public void DeletesOnlyConfirmedLibraryFile()
    {
        Seed(new(0, [new("甲", "A"), new("甲", "B"), new("丙", "C")]));
        var store = new DraftStore(folder);
        var entries = store.Load().Open;
        var external = Path.Combine(folder, "原件.txt");
        File.WriteAllText(external, "保留");
        var id = entries[1].Id;
        entries[1] = entries[1] with { Source = new SourceFile(external, "hash") };
        store.Save(new(0, [entries[0]], [entries[1]], [entries[2]]), [(id, "修改")]);
        store.CreateCategory("工作");
        store.MoveNote(id, "工作");
        var path = store.BodyPath(id);
        var version = Assert.Single(store.History(id));
        Assert.Throws<IOException>(() => store.DeleteNote(id, store.BodyPath(entries[0].Id)));
        using (File.Open(Path.Combine(folder, "library.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => store.DeleteNote(id, path));
        Assert.Equal("修改", File.ReadAllText(path));
        Assert.True(File.Exists(version));
        Assert.Empty(store.DeleteNote(id, path).Remaining);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(version));
        Assert.Equal("保留", File.ReadAllText(external));
        Assert.Equal("A", store.Read(entries[0].Id));
        Assert.Empty(store.Load().Closed);
        store.DeleteNote(entries[2].Id, store.BodyPath(entries[2].Id));
        var last = store.BodyPath(entries[0].Id);
        store.DeleteNote(entries[0].Id, last);
        Assert.False(File.Exists(last));
        var reopened = new DraftStore(folder);
        var state = reopened.Load();
        Assert.Empty(state.Trash);
        Assert.Equal("", reopened.Read(Assert.Single(state.Open).Id));
    }

    /// <summary>真实目录移动、重名、重启、改名、迁移和返回未分类均保持笔记身份。</summary>
    [Fact]
    public void CategoriesFollowNotesAndStorage()
    {
        var store = new DraftStore(folder);
        var data = store.Load();
        var id = data.Open[0].Id;
        store.Save(data, [(id, "原文")]);
        store.CreateCategory("工作");
        store.CreateCategory("空分类");
        Assert.Throws<InvalidDataException>(() => store.CreateCategory(".."));
        Assert.Throws<InvalidDataException>(() => store.CreateCategory("非法/分类"));
        Assert.Throws<IOException>(() => store.CreateCategory("工作"));
        var original = store.BodyPath(id);
        var existing = Path.Combine(store.NotesFolder, "工作", "未命名.txt");
        File.WriteAllText(existing, "其他内容");
        using (File.Open(Path.Combine(folder, "library.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => store.MoveNote(id, "工作"));
        Assert.True(File.Exists(original));
        store.MoveNote(id, "工作");
        Assert.False(File.Exists(original));
        Assert.Equal("其他内容", File.ReadAllText(existing));
        store = new DraftStore(folder);
        data = store.Load();
        Assert.Equal("工作", data.Open[0].Category);
        Assert.Equal("未命名 (2).txt", Path.GetFileName(store.BodyPath(id)));
        Assert.Equal("原文", store.Read(id));
        data.Open[0] = data.Open[0] with { Name = "周报" };
        store.Save(data, [(id, "新内容")]);
        Assert.Equal(Path.Combine(store.NotesFolder, "工作", "周报.txt"), store.BodyPath(id));
        var moved = store.Relocate(Path.Combine(folder, "新库"));
        Assert.Contains("空分类", moved.Categories());
        Assert.Equal("新内容", moved.Read(id));
        moved.MoveNote(id, "");
        Assert.Equal(Path.Combine(moved.NotesFolder, "周报.txt"), moved.BodyPath(id));
        Assert.Equal("新内容", moved.Read(id));
    }

    /// <summary>合并涉及打开与关闭的来源时，只有索引成功发布后才回收所选项，保留模式不改变来源状态。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MergeRespectsOriginals(bool keep)
    {
        Seed(new(0, [new("甲", "A"), new("乙", "B"), new("丙", "C"), new("丁", "D")]));
        var store = new DraftStore(folder);
        var entries = store.Load().Open;
        store.Save(new(0, [entries[0], entries[1]], [entries[2]], [entries[3]]), []);
        Guid[] recycle = keep ? [] : [entries[0].Id, entries[2].Id];
        var result = new MergedNote("A\r\nC", []);
        using (File.Open(Path.Combine(folder, "library.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => store.SaveMerge("合并笔记", result, recycle));
        Assert.Single(store.Load().Trash);
        Assert.Equal(2, store.Load().Open.Length);
        Assert.Single(store.Load().Closed);
        var merged = store.SaveMerge("合并笔记", result, recycle);
        var after = new DraftStore(folder).Load();
        Assert.Equal(merged.Id, after.Open[after.Selected].Id);
        Assert.Equal(result.Text, store.Read(merged.Id));
        Assert.Contains(after.Open, p => p.Id == entries[1].Id);
        Assert.Contains(after.Trash, p => p.Id == entries[3].Id);
        Assert.Equal(keep ? 1 : 3, after.Trash.Length);
        Assert.Equal(keep, after.Closed.Any(p => p.Id == entries[2].Id));
        Assert.Equal(keep, after.Open.Any(p => p.Id == entries[0].Id));
        Assert.Equal("A", store.Read(entries[0].Id));
        Assert.Equal("C", store.Read(entries[2].Id));
    }

    /// <summary>按指定顺序合并外部文本和本地草稿，验证灰色区间平移与原件保护。</summary>
    [Fact]
    public async Task MergesInOrderWithoutChangingSources()
    {
        var store = new DraftStore(folder);
        var data = store.Load();
        var note = data.Open[0] with { Name = "工作", Completed = [new(3, 2)] };
        data.Open[0] = note;
        store.Save(data, [(note.Id, "甲\n完成")]);
        var path = Path.Combine(folder, "外部.txt");
        File.WriteAllText(path, "计划", System.Text.Encoding.Unicode);
        var file = new MergeItem("外部", path, null);
        var local = new MergeItem("工作", store.BodyPath(note.Id), note);
        var result = await MergeDialog.CombineAsync(store, [file, local], true);
        Assert.Equal("外部\r\n计划\r\n\r\n工作\r\n甲\r\n完成", result.Text);
        var span = Assert.Single(result.Marks);
        Assert.Equal("完成", result.Text.Substring(span.Start, span.Length));
        var reverse = await MergeDialog.CombineAsync(store, [local, file], false);
        Assert.Equal("甲\r\n完成\r\n\r\n计划", reverse.Text);
        Assert.Equal("计划", File.ReadAllText(path));
        Assert.Equal("甲\n完成", store.Read(note.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => MergeDialog.CombineAsync(store, [local], false));
        await Assert.ThrowsAsync<FileNotFoundException>(() => MergeDialog.CombineAsync(store, [local, file with { Detail = path + ".missing" }], true));
        Assert.Single(store.Load().Open);
    }

    /// <summary>检查递归扫描、同名笔记排序与按日期检索，整个过程不写副本。</summary>
    [Fact]
    public void BrowsesLocalNotes()
    {
        var sub = Directory.CreateDirectory(Path.Combine(folder, "下层"));
        var first = Path.Combine(sub.FullName, "a.TXT");
        var second = Path.Combine(folder, "a.txt");
        File.WriteAllText(first, "新");
        File.WriteAllText(second, "旧");
        File.WriteAllText(Path.Combine(folder, "b.log"), "忽略");
        File.SetLastWriteTime(second, new DateTime(2020, 1, 15));
        var notes = NoteOrganizer.Scan(folder);
        Assert.Equal(2, notes.Length);
        Assert.Equal(first, notes[0].FullPath);
        Assert.Equal(second, Assert.Single(NoteOrganizer.Filter(notes, "2020-01")).FullPath);
        Assert.Equal(first, Assert.Single(NoteOrganizer.Filter(notes, "下层")).FullPath);
        Assert.Equal(2, NoteOrganizer.Filter(notes, "A.TxT").Count());
        Assert.Equal(3, Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length);
    }

    /// <summary>验证搜索跨组勾选、配置目录、同名避让、来源去重与重启后的独立编辑。</summary>
    [Fact]
    public async Task ImportsOnlyCheckedNotes()
    {
        var home = Path.Combine(folder, "配置");
        var store = new DraftStore(home);
        store.Load();
        store = store.Relocate(Path.Combine(folder, "自选", "FlowNote"));
        var a = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "甲")).FullName, "工作.txt");
        var b = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "乙")).FullName, "工作.txt");
        var ignored = Path.Combine(folder, "不导入.txt");
        File.WriteAllText(a, "第一份", System.Text.Encoding.Unicode);
        File.WriteAllText(b, "第二份");
        File.WriteAllText(ignored, "原文");
        var list = NoteOrganizer.Scan(folder, store.NotesFolder);
        Assert.DoesNotContain(list, n => n.FullPath.StartsWith(store.NotesFolder));
        Assert.All(list, n => Assert.False(n.Chosen));
        foreach (var row in NoteOrganizer.Filter(list, "工作")) row.Chosen = true;
        var chosen = list.Where(n => n.Chosen).Select(n => n.FullPath).ToArray();
        Assert.Equal(2, chosen.Length);
        var result = await store.ImportSelectedAsync([.. chosen, Path.Combine(folder, "失效.txt")], keepOriginal: true);
        Assert.Equal(2, result.Added.Count);
        Assert.Single(result.Errors);
        Assert.True(File.Exists(Path.Combine(store.NotesFolder, "工作.txt")));
        Assert.True(File.Exists(Path.Combine(store.NotesFolder, "工作 (2).txt")));
        Assert.False(File.Exists(Path.Combine(store.NotesFolder, "不导入.txt")));
        var reopened = DraftStore.Configured(home);
        var library = reopened.Load();
        Assert.Equal(3, library.Open.Length);
        var first = library.Open.Single(n => n.ImportedFrom?.Path == a);
        Assert.Null(first.Source);
        Assert.Equal("第一份", reopened.Read(first.Id));
        reopened.Save(library, [(first.Id, "库内修改")]);
        Assert.Equal("第一份", File.ReadAllText(a));
        Assert.Equal(2, (await reopened.ImportSelectedAsync(chosen)).Skipped);
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
        File.WriteAllText(b, "更新");
        var moved = await reopened.ImportSelectedAsync(chosen);
        var added = Assert.Single(moved.Added);
        Assert.Equal(1, moved.Moved);
        Assert.False(File.Exists(b));
        Assert.True(File.Exists(ignored));
        Assert.Equal("更新", reopened.Read(added.Id));
        Assert.Equal("库内修改", reopened.Read(first.Id));
    }

    /// <summary>索引被锁时不得清理原件，正常移动必须按字节保留 UTF-16 编码。</summary>
    [Fact]
    public async Task MovesOnlyAfterIndexCommit()
    {
        var home = Path.Combine(folder, "笔记库");
        var store = new DraftStore(home);
        store.Load();
        var source = Path.Combine(folder, "原文.txt");
        File.WriteAllText(source, "测试\r\n换行", System.Text.Encoding.Unicode);
        var bytes = File.ReadAllBytes(source);
        using (File.Open(Path.Combine(home, "library.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<IOException>(() => store.ImportSelectedAsync([source]));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        var result = await store.ImportSelectedAsync([source]);
        Assert.Equal(1, result.Moved);
        Assert.False(File.Exists(source));
        Assert.Equal(bytes, File.ReadAllBytes(store.BodyPath(Assert.Single(result.Added).Id)));
    }

    /// <summary>模拟旧版会话，覆盖迁移与无效索引保护。</summary>
    private void Seed(Session session)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "session.json"), System.Text.Json.JsonSerializer.Serialize(session));
    }

    /// <summary>迁移保留旧数据，修改单页不触碰其它正文，历史仅保留五版。</summary>
    [Fact]
    public void MigratesAndWritesOnlyChangedBody()
    {
        Seed(new(1, [new("甲", "保留"), new("乙", "初始")]));
        var store = new DraftStore(folder);
        var data = store.Load();
        Assert.Equal(1, data.Selected);
        var id = data.Open[1].Id;
        var other = data.Open[0].Id;
        using (File.Open(store.BodyPath(other), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            for (int i = 1; i <= 7; i++) store.Save(data, [(id, $"版本{i}")]);
            Assert.Equal("版本7", store.Read(store.Load().Open[1].Id));
        }
        Assert.Equal("保留", store.Read(other));
        Assert.Empty(store.History(other));
        Assert.Equal(5, store.History(id).Length);
        Assert.Equal("版本6", File.ReadAllText(store.History(id)[0]));
        Assert.True(File.Exists(Path.Combine(folder, "session.json")));
    }

    /// <summary>关闭、回收与恢复只变更索引，不影响内容。</summary>
    [Fact]
    public void KeepsClosedAndTrashedNotes()
    {
        Seed(new(0, [new("甲", "A"), new("乙", "B"), new("丙", "C")]));
        var store = new DraftStore(folder);
        var items = store.Load().Open;
        store.Save(new(0, [items[0]], [items[1]], [items[2]]), []);
        var state = store.Load();
        Assert.Equal("B", store.Read(state.Closed.Single().Id));
        Assert.Equal("C", store.Read(state.Trash.Single().Id));
        store.Save(new(1, [items[0], state.Closed[0]], [], state.Trash), []);
        Assert.Equal("B", store.Read(store.Load().Open[1].Id));
    }

    /// <summary>写回保留字节序与换行，外部修改或删除后不得覆盖。</summary>
    [Fact]
    public async Task GuardsOriginal()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "原件.txt");
        File.WriteAllText(path, "甲\n乙", System.Text.Encoding.Unicode);
        var (source, body) = await SourceFile.Open(path);
        Assert.Equal("甲\n乙", body);
        var saved = source.Write("甲\r\n丙");
        Assert.Equal("甲\n丙", File.ReadAllText(path));
        Assert.Equal(255, File.ReadAllBytes(path)[0]);
        Assert.Equal(saved, (await SourceFile.Open(path)).Source);
        File.WriteAllText(path, "外部更新");
        Assert.Throws<IOException>(() => saved.Write("冲突"));
        Assert.Equal("外部更新", File.ReadAllText(path));
        File.Delete(path);
        Assert.Throws<FileNotFoundException>(() => saved.Write("冲突"));
        Assert.False(File.Exists(path));
    }

    /// <summary>旧索引越界时停止迁移。</summary>
    [Fact]
    public void RejectsInvalidSelection()
    {
        Seed(new(2, [new("甲", "保留")]));
        Assert.Throws<InvalidDataException>(() => new DraftStore(folder).Load());
    }

    /// <summary>旧编号迁移、重名和改名均不得覆盖已有同名文件。</summary>
    [Fact]
    public void MigratesTitlesAndRelocates()
    {
        var notes = Directory.CreateDirectory(Path.Combine(folder, "Notes")).FullName;
        var a = new Entry(Guid.NewGuid(), "笔记");
        var b = new Entry(Guid.NewGuid(), "笔记.txt");
        var c = new Entry(Guid.NewGuid(), "已删除");
        var library = new Library(0, [a], [b], [c]);
        File.WriteAllText(Path.Combine(folder, "library.json"), System.Text.Json.JsonSerializer.Serialize(library));
        foreach (var entry in new[] { a, b, c })
            File.WriteAllText(Path.Combine(notes, $"{entry.Id:N}.txt"), entry.Name);
        var store = DraftStore.Configured(folder);
        store.Load();
        Assert.Equal("笔记.txt", Path.GetFileName(store.BodyPath(a.Id)));
        Assert.Equal("笔记 (2).txt", Path.GetFileName(store.BodyPath(b.Id)));
        Assert.False(File.Exists(Path.Combine(notes, $"{a.Id:N}.txt")));
        File.WriteAllText(Path.Combine(notes, "会议.txt"), "禁止覆盖");
        library.Open[0] = a with { Name = "会议" };
        store.Save(library, [(a.Id, "更新")]);
        Assert.Equal("会议 (2).txt", Path.GetFileName(store.BodyPath(a.Id)));
        Assert.Equal("禁止覆盖", File.ReadAllText(Path.Combine(notes, "会议.txt")));
        Assert.False(File.Exists(Path.Combine(notes, "笔记.txt")));
        var target = Path.Combine(folder, "新目录", "FlowNote");
        store.Relocate(target, keepBackup: true);
        var moved = DraftStore.Configured(folder);
        var loaded = moved.Load();
        Assert.Equal(target, moved.Root);
        Assert.Equal("更新", moved.Read(a.Id));
        Assert.Equal("更新", store.Read(a.Id));
        Assert.Equal("笔记", File.ReadAllText(Assert.Single(moved.History(a.Id))));
        Assert.Equal(b.Name, moved.Read(loaded.Closed.Single().Id));
        Assert.Equal(c.Name, moved.Read(loaded.Trash.Single().Id));
        Assert.Throws<IOException>(() => moved.Relocate(folder));
        Assert.Equal(target, DraftStore.Configured(folder).Root);
    }

    /// <summary>默认移动仅清理已验证的库文件；普通文件、非程序备份以及失败前的源文件必须保留。</summary>
    [Fact]
    public void MovesVerifiedFilesOnly()
    {
        var home = Path.Combine(folder, "原库");
        var store = new DraftStore(home);
        var library = store.Load();
        var id = library.Open[0].Id;
        store.Save(library, [(id, "原始笔记")]);
        var unrelated = Path.Combine(store.NotesFolder, "其他文件.txt");
        var personal = Path.Combine(store.NotesFolder, $"{id:N}.个人.bak");
        File.WriteAllText(unrelated, "保留");
        File.WriteAllText(personal, "个人备份");
        var target = Path.Combine(folder, "新库");
        var moved = store.Relocate(target);
        Assert.Equal(0, moved.RetainedFiles);
        Assert.False(File.Exists(store.BodyPath(id)));
        Assert.False(File.Exists(Path.Combine(home, "library.json")));
        Assert.Equal("保留", File.ReadAllText(unrelated));
        Assert.Equal("个人备份", File.ReadAllText(personal));
        Assert.Equal("原始笔记", moved.Read(id));
        Assert.Single(moved.History(id));
        Assert.Equal(target, DraftStore.Configured(home).Root);
        using var locked = File.Open(moved.BodyPath(id), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.ThrowsAny<IOException>(() => moved.Relocate(Path.Combine(folder, "失败目录")));
        Assert.Equal(target, DraftStore.Configured(home).Root);
        Assert.True(File.Exists(moved.BodyPath(id)));
    }

    /// <summary>重排后立即退出验证顺序与当前页，批量关闭时未保存的正文也能恢复。</summary>
    private void CheckTabActions()
    {
        var store = new DraftStore(Path.Combine(folder, "标签"));
        var state = new Library(1, [new(Guid.NewGuid(), "甲"), new(Guid.NewGuid(), "乙"), new(Guid.NewGuid(), "丙")], [], []);
        store.Load();
        store.Save(state, state.Open.Select(n => (n.Id, n.Name)).ToArray());
        var window = new MainWindow(store);
        var host = (ContentControl)window.FindName("Host");
        var editor = host.Content;
        window.MoveTab(0, 3);
        window.MoveTab(1, 0);
        Assert.Same(editor, host.Content);
        window.Close();
        var sorted = store.Load();
        Assert.Equal(new[] { "丙", "乙", "甲" }, sorted.Open.Select(p => p.Name));
        Assert.Equal(1, sorted.Selected);
        var next = new MainWindow(store);
        var surface = (FrameworkElement)next.Content;
        surface.Measure(new Size(920,620));
        surface.Arrange(new Rect(0,0,920,620));
        surface.UpdateLayout();
        var tabs = (ListBox)next.FindName("Tabs");
        var tab = (ListBoxItem)tabs.ItemContainerGenerator.ContainerFromIndex(0);
        var border = (Border)tab.Template.FindName("Tab", tab);
        var menu = border.ContextMenu;
        menu.PlacementTarget = border;
        var active = (ContentControl)next.FindName("Host");
        ((NoteEditor)active.Content).Text = "批量关闭前的输入";
        menu.Items.OfType<MenuItem>().Single(i => i.Tag is "Others").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Single(tabs.Items.Cast<object>());
        Assert.Equal("丙", ((NoteEditor)active.Content).Text);
        TabAction(next, 0, "All");
        Assert.Single(tabs.Items.Cast<object>());
        Assert.Empty(((NoteEditor)active.Content).Text);
        next.Close();
        var final = store.Load();
        Assert.Equal(3, final.Closed.Length);
        Assert.Empty(final.Trash);
        Assert.Equal("批量关闭前的输入", store.Read(state.Open[1].Id));
    }

    /// <summary>模拟右键命中指定标签，复用真实菜单命令及窗口模板。</summary>
    private static void TabAction(MainWindow window, int index, string action)
    {
        var surface = (FrameworkElement)window.Content;
        surface.Measure(new Size(920,620));
        surface.Arrange(new Rect(0,0,920,620));
        surface.UpdateLayout();
        var tabs = (ListBox)window.FindName("Tabs");
        var tab = (ListBoxItem)tabs.ItemContainerGenerator.ContainerFromIndex(index);
        var border = (Border)tab.Template.FindName("Tab", tab);
        var menu = border.ContextMenu;
        menu.PlacementTarget = border;
        menu.Items.OfType<MenuItem>().Single(i => Equals(i.Tag, action)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    /// <summary>验证非活动页固定、拖动边界、跨重启顺序和批量关闭保护。</summary>
    private void CheckPinnedTabs()
    {
        var store = new DraftStore(Path.Combine(folder, "固定标签"));
        store.Load();
        var items = new[] { "甲", "乙", "丙", "丁" }.Select(n => new Entry(Guid.NewGuid(), n)).ToArray();
        store.Save(new Library(0, items, [], []), items.Select(i => (i.Id, i.Name)).ToArray());
        var window = new MainWindow(store);
        TabAction(window, 2, "Pin");
        TabAction(window, 3, "Pin");
        window.MoveTab(0, 4);
        window.MoveTab(3, 0);
        window.Close();
        var state = store.Load();
        Assert.Equal(new[] { "丁", "丙", "乙", "甲" }, state.Open.Select(p => p.Name));
        Assert.Equal("甲", state.Open[state.Selected].Name);
        Assert.Equal(new[] { true, true, false, false }, state.Open.Select(p => p.Pinned));
        var restored = new MainWindow(store);
        TabAction(restored, 2, "Others");
        var tabs = (ListBox)restored.FindName("Tabs");
        Assert.Equal(3, tabs.Items.Count);
        TabAction(restored, 0, "All");
        TabAction(restored, 0, "All");
        Assert.Equal(2, tabs.Items.Count);
        TabAction(restored, 0, "Pin");
        TabAction(restored, 0, "All");
        restored.Close();
        var final = store.Load();
        Assert.Equal("丙", Assert.Single(final.Open).Name);
        Assert.True(final.Open[0].Pinned);
        Assert.All(final.Closed, p => Assert.False(p.Pinned));
    }

    /// <summary>右键未选中标签时，菜单路径取自命中的标签，不能误用当前页。</summary>
    private static void CheckLocation(MainWindow window, int index, string expected)
    {
        var tabs = (ListBox)window.FindName("Tabs");
        var tab = (ListBoxItem)tabs.ItemContainerGenerator.ContainerFromIndex(index);
        var border = (Border)tab.Template.FindName("Tab", tab);
        var menu = border.ContextMenu;
        menu.PlacementTarget = border;
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert.Equal(expected, ((MenuItem)menu.Items[2]).Tag);
        Assert.Equal(expected, ((MenuItem)menu.Items[3]).Tag);
    }

    /// <summary>使用真实段落选区验证整行移至末尾、取消完成和撤销，保留行内灰色标记。</summary>
    private static void CheckTaskOrder()
    {
        var editor = new NoteEditor("第一项\r\n第二项\r\n已完成", [new(10, 3)]);
        editor.Measure(new Size(480,300));
        editor.Arrange(new Rect(0,0,480,300));
        var first = (System.Windows.Documents.Paragraph)editor.Document.Blocks.FirstBlock;
        editor.Selection.Select(first.ContentStart, first.ContentEnd);
        editor.SetCompleted(true);
        Assert.Equal("第二项\r\n已完成\r\n第一项", editor.Text);
        Assert.Equal(new CompletedRange[] { new(5,3), new(10,3) }, editor.Completed());
        Assert.True(editor.CanUndo, "缺少撤销记录");
        Assert.True(editor.Undo());
        Assert.Equal("第一项\r\n第二项\r\n已完成", editor.Text);
        Assert.True(editor.Redo());
        var last = (System.Windows.Documents.Paragraph)editor.Document.Blocks.LastBlock;
        editor.Selection.Select(last.ContentStart, last.ContentEnd);
        editor.SetCompleted(false);
        Assert.Equal("第二项\r\n第一项\r\n已完成", editor.Text);
        Assert.Equal(new CompletedRange(10,3), Assert.Single(editor.Completed()));
    }

    /// <summary>在独立 STA 线程加载真实窗口，验证切页与防抖到期前退出不丢失内容。</summary>
    [Fact]
    public void FlushesOnClose()
    {
        Exception error = null;
        string phase = "加载窗口";
        var thread = new Thread(() =>
        {
            try
            {
                var store = new DraftStore(folder);
                Seed(new(0, [new("甲", ""), new("乙", "第二页")]));
                var library = store.Load();
                var original = Path.Combine(folder, "带 空格的原件.txt");
                library.Open[1] = library.Open[1] with { Source = new SourceFile(original, "test") };
                store.Save(library, []);
                // 消息循环只加载窗口样式，避免触发正式启动逻辑、占用单实例锁或访问用户笔记库。
                var app = new Application
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown,
                    Resources = new ResourceDictionary { Source = new Uri("/FlowNote;component/FlowStyles.xaml", UriKind.Relative) }
                };
                var window = new MainWindow(store);
                new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                var browser = new NoteBrowser(window, folder);
                browser.Close();
                var merge = new MergeDialog(window, library.Open.Select(n => new MergeItem(n.Name, "已打开", n) { Selected = true }));
                Assert.NotNull(merge.Icon);
                Assert.NotNull(window.Icon);
                Assert.Equal(2, merge.Selection.Length);
                Assert.False(merge.KeepOriginals);
                var keepNotes = (CheckBox)merge.FindName("KeepNotes");
                keepNotes.IsChecked = true;
                Assert.True(merge.KeepOriginals);
                keepNotes.IsChecked = false;
                var panel = (FrameworkElement)merge.Content;
                panel.Measure(new Size(580,510));
                panel.Arrange(new Rect(0,0,580,510));
                panel.UpdateLayout();
                var mergeCanvas = new DrawingVisual();
                using (var drawing = mergeCanvas.RenderOpen())
                {
                    drawing.DrawRectangle(Brushes.White, null, new Rect(0,0,580,510));
                    drawing.DrawRectangle(new VisualBrush(panel), null, new Rect(26,20,528,470));
                }
                var mergeImage = new RenderTargetBitmap(580,510,96,96,PixelFormats.Pbgra32);
                mergeImage.Render(mergeCanvas);
                var mergeEncoder = new PngBitmapEncoder();
                mergeEncoder.Frames.Add(BitmapFrame.Create(mergeImage));
                using (var output = File.Create(Path.Combine(AppContext.BaseDirectory, "merge.png")))
                    mergeEncoder.Save(output);
                merge.Close();
                window.Measure(new Size(920, 620));
                window.Arrange(new Rect(0, 0, 920, 620));
                var host = (ContentControl)window.FindName("Host");
                var preview = new RenderTargetBitmap(920, 620, 96, 96, PixelFormats.Pbgra32);
                var surface = (FrameworkElement)window.Content;
                // 最小窗口下，标签滚动区域应给新建按钮留出空间。
                surface.Measure(new Size(window.MinWidth, 620));
                surface.Arrange(new Rect(0, 0, window.MinWidth, 620));
                surface.UpdateLayout();
                var createTab = (Button)window.FindName("NewNote");
                Assert.Null(window.FindName("CloseAllButton"));
                var createOrigin = createTab.TranslatePoint(new Point(), surface);
                var tabStrip = (ListBox)window.FindName("Tabs");
                Assert.True(tabStrip.TranslatePoint(new Point(), surface).X + tabStrip.ActualWidth <= createOrigin.X);
                Assert.True(createTab.ActualWidth > 0 && createOrigin.X + createTab.ActualWidth <= window.MinWidth);
                surface.Measure(new Size(920, 620));
                surface.Arrange(new Rect(0, 0, 920, 620));
                surface.UpdateLayout();
                var canvas = new DrawingVisual();
                using (var drawing = canvas.RenderOpen())
                {
                    drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 920, 620));
                    drawing.DrawRectangle(new VisualBrush(surface) { AutoLayoutContent = false }, null, new Rect(0, 0, 920, 620));
                }
                preview.Render(canvas);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(preview));
                using (var output = File.Create(Path.Combine(AppContext.BaseDirectory, "preview.png")))
                    encoder.Save(output);
                // 校验最小宽度与宽屏时品牌区、快捷操作区和窗口控制区不相互遮挡。
                var bar = (DockPanel)window.FindName("TitleBar");
                foreach (int width in new[] { 658, 735, 780, 1920, 920 })
                {
                    surface.Width = width;
                    surface.Measure(new Size(width, 620));
                    surface.Arrange(new Rect(0, 0, width, 620));
                    surface.UpdateLayout();
                    var brand = (FrameworkElement)bar.Children[2];
                    var actions = (FrameworkElement)bar.Children[1];
                    Assert.True(brand.TranslatePoint(new Point(brand.ActualWidth, 0), bar).X <=
                        actions.TranslatePoint(new Point(), bar).X);
                    Assert.True(brand.ActualWidth >= brand.DesiredSize.Width - brand.Margin.Left);
                }
                CheckLocation(window, 0, store.BodyPath(library.Open[0].Id));
                CheckLocation(window, 1, original);
                // 菜单浏览与筛选不得更换编辑器或丢失正在编辑的选区。
                var before = host.Content;
                store.CreateCategory("工作");
                store.CreateCategory("生活");
                var toggle = (Button)window.FindName("MenuToggle");
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                // 离屏渲染时显式指定客户区，防止 VisualBrush 按内容最小尺寸重新布局。
                surface.Width = 920;
                surface.Height = 620;
                surface.Measure(new Size(920,620));
                surface.Arrange(new Rect(0,0,920,620));
                surface.UpdateLayout();
                var list = (ListBox)window.FindName("MenuNotes");
                Assert.Equal(2, list.Items.Count);
                var sidebar = (ListBox)window.FindName("Categories");
                Assert.Equal(7, sidebar.Items.Count);
                sidebar.SelectedIndex = 5;
                Assert.Empty(list.Items.Cast<object>());
                sidebar.SelectedIndex = 0;
                surface.UpdateLayout();
                var menuShot = new RenderTargetBitmap(920,620,96,96,PixelFormats.Pbgra32);
                var pageCanvas = new DrawingVisual();
                using (var drawing = pageCanvas.RenderOpen())
                {
                    drawing.DrawRectangle(Brushes.White, null, new Rect(0,0,920,620));
                    drawing.DrawRectangle(new VisualBrush(surface) { AutoLayoutContent = false }, null, new Rect(0,0,920,620));
                }
                menuShot.Render(pageCanvas);
                var menuEncoder = new PngBitmapEncoder();
                menuEncoder.Frames.Add(BitmapFrame.Create(menuShot));
                using (var output = File.Create(Path.Combine(AppContext.BaseDirectory, "library.png")))
                    menuEncoder.Save(output);
                ((TextBox)window.FindName("MenuSearch")).Text = "乙";
                Assert.Single(list.Items.Cast<object>());
                ((ListBox)window.FindName("Categories")).SelectedIndex = 3;
                Assert.Empty(list.Items.Cast<object>());
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                surface.ClearValue(FrameworkElement.WidthProperty);
                surface.ClearValue(FrameworkElement.HeightProperty);
                Assert.Same(before, host.Content);
                Assert.Equal(Visibility.Visible, ((DockPanel)window.FindName("EditorPage")).Visibility);
                var settings = window.SettingsMenu(new Button());
                var menus = new DrawingVisual();
                using (var draw = menus.RenderOpen())
                {
                    draw.DrawRectangle(Brushes.WhiteSmoke, null, new Rect(0,0,740,350));
                    int x = 10;
                    foreach (var popup in new[] {settings, ((NoteEditor)host.Content).ContextMenu})
                    {
                        popup.Measure(new Size(400,330));
                        popup.Arrange(new Rect(popup.DesiredSize));
                        popup.UpdateLayout();
                        draw.DrawRectangle(new VisualBrush(popup), null, new Rect(new Point(x,10),popup.DesiredSize));
                        x += (int)popup.DesiredSize.Width;
                    }
                }
                var rendered = new RenderTargetBitmap(740,350,96,96,PixelFormats.Pbgra32);
                rendered.Render(menus);
                var snapshot = new PngBitmapEncoder();
                snapshot.Frames.Add(BitmapFrame.Create(rendered));
                using (var output = File.Create(Path.Combine(AppContext.BaseDirectory, "menus.png")))
                    snapshot.Save(output);
                phase = "验证任务排序";
                CheckTaskOrder();
                var marked = new NoteEditor("第一行\n第二行");
                var partial = new NoteEditor("已做和未做");
                var run = (System.Windows.Documents.Run)((System.Windows.Documents.Paragraph)partial.Document.Blocks.FirstBlock).Inlines.FirstInline;
                partial.Selection.Select(run.ContentStart, run.ContentStart.GetPositionAtOffset(2));
                ((MenuItem)partial.ContextMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(new CompletedRange(0, 2), Assert.Single(partial.Completed()));
                Assert.Equal("已做和未做", partial.Text);
                var separate = new NoteEditor("一二三四五", [new(1, 1), new(3, 1)]);
                Assert.Equal(new CompletedRange[] { new(1, 1), new(3, 1) }, separate.Completed());
                marked.SelectAll();
                marked.SetCompleted(true);
                Assert.Equal("第一行\n第二行", marked.Text);
                Assert.Equal(2, marked.Completed().Length);
                var restored = new NoteEditor(marked.Text, marked.Completed());
                Assert.Equal(marked.Completed(), restored.Completed());
                restored.SelectAll();
                restored.SetCompleted(false);
                Assert.Empty(restored.Completed());
                ((NoteEditor)host.Content).Text = "自动保存";
                // 运行消息循环，让真实防抖计时器与后台保存完成。
                var loop = new DispatcherFrame();
                var deadline = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                deadline.Tick += (_, _) => loop.Continue = false;
                deadline.Start();
                phase = "等待自动保存";
                Dispatcher.PushFrame(loop);
                deadline.Stop();
                Assert.Equal("自动保存", store.Read(store.Load().Open[0].Id));
                ((NoteEditor)host.Content).Text = "第一页";
                ((NoteEditor)host.Content).SelectAll();
                ((NoteEditor)host.Content).SetCompleted(true);
                ((ListBox)window.FindName("Tabs")).SelectedIndex = 1;
                Assert.Equal("第二页", ((NoteEditor)host.Content).Text);
                var titleHost = (ContentControl)window.FindName("TitleHost");
                ((TextBox)titleHost.Content).Text = "已有笔记改名";
                ((Button)window.FindName("NewNote")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var title = (TextBox)titleHost.Content;
                Assert.Equal("未命名", title.SelectedText);
                title.SelectedText = "会议纪要";
                ((NoteEditor)host.Content).Text = "议程";
                ((ListBox)window.FindName("Tabs")).SelectedIndex = 1;
                Assert.Equal("已有笔记改名", ((TextBox)titleHost.Content).Text);
                phase = "等待退出写盘";
                window.Close();
                var data = store.Load();
                Assert.Equal(new Note("已有笔记改名", "第二页"), new Note(data.Open[1].Name, store.Read(data.Open[1].Id)));
                Assert.Equal(new Note("会议纪要", "议程"), new Note(data.Open[2].Name, store.Read(data.Open[2].Id)));
                Assert.Equal("第一页", store.Read(data.Open[0].Id));
                Assert.Equal(new CompletedRange(0, 3), Assert.Single(data.Open[0].Completed));
                Assert.Equal(1, data.Selected);
                // 使用实际关闭按钮，验证未等到防抖保存就关闭、退出和重新加载的路径。
                phase = "重新打开";
                var reopened = new MainWindow(store);
                var reopenedSurface = (FrameworkElement)reopened.Content;
                reopenedSurface.Measure(new Size(920, 620));
                reopenedSurface.Arrange(new Rect(0, 0, 920, 620));
                reopenedSurface.UpdateLayout();
                var tabs = (ListBox)reopened.FindName("Tabs");
                var tab = (ListBoxItem)tabs.ItemContainerGenerator.ContainerFromIndex(1);
                var close = (Button)tab.Template.FindName("CloseNote", tab);
                ((NoteEditor)((ContentControl)reopened.FindName("Host")).Content).Text = "关闭前输入";
                close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                phase = "关闭后保存";
                reopened.Close();
                var afterClose = new DraftStore(folder).Load();
                Assert.Equal(2, afterClose.Open.Length);
                Assert.Equal("关闭前输入", store.Read(Assert.Single(afterClose.Closed).Id));
                phase = "标签排序及批量关闭";
                CheckTabActions();
                phase = "固定标签";
                CheckPinnedTabs();
                phase = "扩展标签隔离";
                CheckExtensionTab();
                phase = "应用退出";
                app.Shutdown();
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), phase);
        Assert.Null(error);
    }

    /// <summary>验证扩展前后台切页与批量关闭不会把扩展写入笔记清单或最近关闭。</summary>
    private void CheckExtensionTab()
    {
        var root = Path.Combine(folder, "Extensions");
        var settings = Path.Combine(folder, "Settings");
        var package = Path.Combine(root, "fixture");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "worker.exe"), "");
        File.WriteAllText(Path.Combine(package, "extension.json"), """
            {"Protocol":1,"Id":"fixture","Name":"测试扩展","Version":"1.0","Executable":"worker.exe",
             "Title":"数据","Default":"","Columns":["结果"]}
            """);
        var manager = new ExtensionManager(root, settings);
        var extension = Assert.Single(manager.Discover());
        Assert.Empty(manager.ReadSettings().Enabled);
        manager.SaveSettings(new(["fixture"]));
        var notes = new DraftStore(Path.Combine(folder, "扩展隔离"));
        var baseline = notes.Load();
        var window = new MainWindow(notes, root, settings);
        var dispatcher = window.Dispatcher;
        var previousContext = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var loaded = window.LoadExtensions();
            var frame = new DispatcherFrame();
            _ = loaded.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            loaded.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        window.OpenExtension(extension);
        var tabs = (ListBox)window.FindName("Tabs");
        Assert.Equal(baseline.Open.Length + 1, tabs.Items.Count);
        Assert.IsType<FeedView>(((ContentControl)window.FindName("Host")).Content);
        TabAction(window, tabs.SelectedIndex, "Others");
        Assert.Equal(2, tabs.Items.Count);
        window.Close();
        var saved = notes.Load();
        Assert.DoesNotContain(saved.Open.Concat(saved.Closed), entry => entry.Name == "测试扩展");
        Assert.Single(saved.Open);
        Assert.Equal(0, saved.Selected);
    }

    /// <summary>安装和更新只替换目标 ID 的完整包，卸载后保留单独存放的配置。</summary>
    [Fact]
    public void ManagesExtensionPackages()
    {
        var root = Path.Combine(folder, "installed");
        var package = Path.Combine(folder, "package");
        var manager = new ExtensionManager(root, folder);
        Assert.Empty(manager.Discover());
        Directory.CreateDirectory(package);
        var manifest = Path.Combine(package, "extension.json");
        var original = """
            {"Protocol":1,"Id":"fixture","Name":"测试扩展","Version":"1.0","Executable":"worker.exe",
             "Title":"数据","Default":"","Columns":["结果"]}
            """;
        File.WriteAllText(manifest, original);
        Assert.ThrowsAny<IOException>(() => ExtensionManager.ReadPackage(package));
        File.WriteAllText(Path.Combine(package, "worker.exe"), "");
        manager.Install(ExtensionManager.ReadPackage(package), update: false);
        var installed = Assert.Single(manager.Discover());
        Assert.Empty(manager.ReadSettings().Enabled);
        var options = manager.OptionsFile(installed.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(options)!);
        File.WriteAllText(options, "preferences");
        File.WriteAllText(manifest, original.Replace("1.0", "1.1"));
        manager.Install(ExtensionManager.ReadPackage(package), update: true);
        var updated = Assert.Single(manager.Discover());
        Assert.Equal("1.1", updated.Manifest.Version);
        manager.Uninstall(updated);
        Assert.Empty(manager.Discover());
        Assert.Equal("preferences", File.ReadAllText(options));
    }

    /// <summary>仅清理本测试生成的临时会话目录。</summary>
    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }
}



