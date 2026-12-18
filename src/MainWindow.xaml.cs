using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FlowNote;

public partial class MainWindow : Window
{
    private sealed class Page(Entry entry, string? initial = null) : INotifyPropertyChanged
    {
        public Entry Data { get; set; } = entry;
        public bool IsExtension { get; }
        public string? ExtensionId { get; }
        public UserControl? ExtensionContent { get; }
        public string Name => Data.Name;
        public bool Pinned => Data.Pinned;

        /// <summary>切换标签固定状态并立即刷新图钉，即使标签已经位于分组边界。</summary>
        public void TogglePin()
        {
            Data = Data with { Pinned = !Pinned };
            PropertyChanged?.Invoke(this, new(nameof(Pinned)));
        }
        public NoteEditor Editor { get; set; } = null!;
        public TextBox Title { get; set; } = null!;
        public string? Initial { get; set; } = initial;
        public bool BodyDirty { get; set; } = initial != null;
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>创建不写入笔记库的扩展标签，关闭时释放视图并从标签栏移除。</summary>
        public Page(ExtensionDefinition extension, UserControl content) : this(new Entry(Guid.NewGuid(), extension.Manifest.Name))
        {
            IsExtension = true;
            ExtensionId = extension.Id;
            ExtensionContent = content;
        }

        /// <summary>只改显示名，不改变原件路径或草稿编号。</summary>
        public bool Rename()
        {
            var value = Title.Text.Trim();
            if (value.Length == 0 || value == Name || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;
            Data = Data with { Name = value };
            PropertyChanged?.Invoke(this, new(nameof(Name)));
            return true;
        }
    }
    private readonly List<Page> closed = [];
    private readonly List<Page> trash = [];
    private bool writing;
    private DraftStore store;
    private bool libraryBusy;
    private int opening;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private Task pending = Task.CompletedTask;
    private int revision;
    private bool dirty;
    private Page Current => (Page)Tabs.SelectedItem;
    private readonly ExtensionManager extensions;
    private Page? lastNote;
    private IEnumerable<Page> OpenNotes => Tabs.Items.Cast<Page>().Where(page => !page.IsExtension);

    /// <summary>启动时恢复各标签和选中位置，加载期间不触发写盘。</summary>
    public MainWindow(DraftStore store, string? extensionRoot = null, string? extensionSettings = null)
    {
        this.store = store;
        InitializeComponent();
        extensions = new(extensionRoot ?? Path.Combine(AppContext.BaseDirectory, "Extensions"),
            extensionSettings ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowNote"));
        StateChanged += (_, _) => WindowSurface.Margin = WindowState == WindowState.Maximized
            ? new Thickness(8) : new Thickness(0);
        var session = store.Load();
        foreach (var item in session.Open) Tabs.Items.Add(new Page(item));
        closed.AddRange(session.Closed.Select(item => new Page(item)));
        trash.AddRange(session.Trash.Select(item => new Page(item)));
        Tabs.SelectedIndex = session.Selected;
        timer.Tick += async (_, _) => await Save();
        Loaded += (_, _) => Current.Editor.Focus();
        Loaded += async (_, _) => await LoadExtensions();
        IsVisibleChanged += (_, _) => RefreshExtensionActivity();
        StateChanged += (_, _) => RefreshExtensionActivity();
        EditorPage.IsVisibleChanged += (_, _) => RefreshExtensionActivity();
        Closed += (_, _) => StopExtensionTabs();
    }

    /// <summary>窄窗口收起按钮文字，给窗口控制键和标题拖动区留出空间。</summary>
    private void FitTitleBar(object sender, SizeChangedEventArgs e)
    {
        MenuLabel.Visibility = e.NewSize.Width < 780 ? Visibility.Collapsed : Visibility.Visible;
        NewLabel.Visibility = e.NewSize.Width < 735 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>标题栏最小化保留当前会话。</summary>
    private void MinimizeWindow(object sender, ExecutedRoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    /// <summary>标题栏按当前窗口状态切换最大化和还原。</summary>
    private void ToggleMaximize(object sender, ExecutedRoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    /// <summary>标题栏关闭先触发保存检查，检查通过后由应用收起到托盘。</summary>
    private void CloseWindow(object sender, ExecutedRoutedEventArgs e) => SystemCommands.CloseWindow(this);

    /// <summary>首次选中才构造编辑器，未访问的标签不加载正文。</summary>
    private void Materialize(Page page)
    {
        if (page.Editor != null) return;
        string body;
        try { body = page.Initial ?? store.Read(page.Data.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 读取失败的标签保留索引，不能把错误提示当正文保存。
            page.Editor = new NoteEditor("读取失败，请检查笔记文件或从历史版本恢复。\n" + ex.Message) { IsReadOnly = true };
            page.Title = new TextBox { Text = page.Name, IsReadOnly = true };
            return;
        }
        page.Initial = null;
        var editor = new NoteEditor(body, page.Data.Completed) { Foreground = Foreground };
        editor.TextChanged += (_, change) =>
        {
            page.BodyDirty = true;
            if (page.Data.Source != null && change.Changes.Any(c => c.AddedLength != 0 || c.RemovedLength != 0))
                page.Data = page.Data with { Modified = true };
            Changed();
        };
        // 每页独立保存标题的撤销记录，避免跨标签撤销时串名。
        var title = new TextBox
        {
            Text = page.Name, FontSize = 21, FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0), Foreground = Foreground, Padding = new Thickness(0),
            ToolTip = "编辑标题（F2），回车进入正文"
        };
        page.Editor = editor;
        page.Title = title;
        title.TextChanged += (_, _) =>
        {
            if (page.Rename()) Changed();
            bool invalid = title.Text.Trim() != page.Name;
            title.Foreground = invalid ? Brushes.Firebrick : Foreground;
            title.ToolTip = invalid ? "名称不能为空或包含文件名禁用字符，将保留上次有效名称" : "编辑标题（F2），回车进入正文";
        };
        title.LostKeyboardFocus += (_, _) => title.Text = page.Name;
        title.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            editor.Focus();
        };
    }

    /// <summary>切换后聚焦当前文档，移除标签产生的短暂无选中状态不写入。</summary>
    private void SelectTab(object sender, SelectionChangedEventArgs e)
    {
        if (Tabs.SelectedIndex < 0) return;
        if (MenuPage.Visibility == Visibility.Visible && !deletingNote) SetMenu(false);
        ExportAction.IsEnabled = HistoryAction.IsEnabled = !Current.IsExtension;
        if (Current.IsExtension)
        {
            TitleHost.Content = null;
            Host.Content = Current.ExtensionContent;
            Hint.Visibility = Visibility.Collapsed;
            Count.Text = $"{Tabs.Items.Count} 个标签";
            Status.Text = "扩展";
            Status.ToolTip = null;
            Tabs.ScrollIntoView(Current);
            Tabs.Focus();
            RefreshExtensionActivity();
            return;
        }
        lastNote = Current;
        Materialize(Current);
        TitleHost.Content = Current.Title;
        Host.Content = Current.Editor;
        Tabs.ScrollIntoView(Current);
        Current.Editor.Focus();
        RefreshExtensionActivity();
        RefreshCount();
        if (IsLoaded) Changed();
        else ShowState();
    }

    /// <summary>按右键命中的标签确定位置，不要求先切换到该标签。</summary>
    private async void PrepareLocation(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        if (menu.PlacementTarget is not FrameworkElement { DataContext: Page page }) return;
        var label = (TextBlock)((MenuItem)menu.Items[0]).Header;
        var reveal = (MenuItem)menu.Items[2];
        var copy = (MenuItem)menu.Items[3];
        foreach (var action in menu.Items.OfType<MenuItem>())
        {
            if (action.Tag is "Pin") action.Header = page.Pinned ? "取消固定" : "固定标签";
            if (action.Tag is "Others") action.IsEnabled = Tabs.Items.Cast<Page>().Any(p => !p.Pinned && p != page);
            if (action.Tag is "All") action.IsEnabled = Tabs.Items.Cast<Page>().Any(p => !p.Pinned);
        }
        reveal.IsEnabled = copy.IsEnabled = false;
        var pin = menu.Items.OfType<MenuItem>().Single(item => item.Tag is "Pin");
        pin.IsEnabled = !page.IsExtension;
        ((MenuItem)menu.Items[menu.Items.Count - 1]).IsEnabled = !page.IsExtension;
        if (page.IsExtension)
        {
            label.Text = "扩展标签";
            return;
        }
        label.Text = "正在获取位置…";
        if (page.Data.Source == null && dirty) await Save();
        var path = page.Data.Source?.Path ?? store.BodyPath(page.Data.Id);
        if (page.Data.Source == null && !File.Exists(path))
        {
            label.Text = "草稿文件不可用，请检查保存状态";
            return;
        }
        label.Text = (page.Data.Source == null ? "本地草稿\n" : "原文件\n") + path;
        reveal.Tag = copy.Tag = path;
        reveal.IsEnabled = copy.IsEnabled = true;
    }

    /// <summary>复制右键目标的完整路径，剪贴板繁忙时保留当前编辑内容。</summary>
    private void CopyLocation(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string path }) return;
        try { Clipboard.SetText(path); }
        catch (System.Runtime.InteropServices.ExternalException) { Status.Text = "剪贴板忙，请重试"; }
    }

    /// <summary>在资源管理器中选中原件，缺失时不改为定位草稿。</summary>
    private void RevealFile(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string path }) return;
        if (!File.Exists(path))
        {
            FlowDialog.Show(this, "文件尚未保存、已移动或无法访问。\n" + path, "FlowNote");
            return;
        }
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = false,
                Arguments = $"/select,\"{Path.GetFullPath(path)}\""
            };
            using var explorer = Process.Start(start);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            FlowDialog.Show(this, "无法打开所在文件夹。\n" + ex.Message, "FlowNote");
        }
    }

    /// <summary>仅统计当前页，空页显示输入提示。</summary>
    private void RefreshCount()
    {
        if (Current.IsExtension) return;
        int length = Current.Editor.Text.Length;
        Count.Text = $"{length:N0} 字符     ·     {Tabs.Items.Count} 个标签";
        Hint.Visibility = length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>连续输入时延后写盘，减少磁盘操作。</summary>
    private void Changed()
    {
        RefreshCount();
        dirty = true;
        revision++;
        ShowState();
        timer.Stop();
        timer.Start();
    }

    /// <summary>区分草稿落盘与原件同步状态，防止误以为自动保存已修改原件。</summary>
    private void ShowState()
    {
        if (Current.IsExtension) return;
        var data = Current.Data;
        Status.ToolTip = data.Source?.Path;
        Status.Text = dirty ? "●  草稿待保存" : data.Source == null ? "●  本地草稿已保存" :
            data.Modified ? "●  草稿已保存 · Ctrl+S 写回原文件" : "●  已关联 " + Path.GetFileName(data.Source.Path);
    }

    /// <summary>串行提交索引与脏页快照，提交失败时保留脏标记供下次重试。</summary>
    private Task QueueSave()
    {
        timer.Stop();
        var open = OpenNotes.ToArray();
        // 在 UI 线程取出格式快照，关闭或移入回收站的脏页也要保留标记。
        foreach (var page in open.Concat(closed).Concat(trash).Where(p => p.BodyDirty))
            page.Data = page.Data with { Completed = page.Editor.Completed() };
        var library = new Library(Math.Max(0, Array.IndexOf(open, lastNote)), open.Select(p => p.Data).ToArray(),
            closed.Select(p => p.Data).ToArray(), trash.Select(p => p.Data).ToArray());
        var changes = open.Concat(closed).Concat(trash).Where(p => p.BodyDirty)
            .Select(p => (p.Data.Id, p.Editor.Text)).ToArray();
        return pending = pending.ContinueWith(_ => store.Save(library, changes), TaskScheduler.Default);
    }

    /// <summary>仅最新快照成功才释放已关闭页的编辑控件，避免并发输入被标记为已保存。</summary>
    private async Task Save()
    {
        if (!dirty) return;
        var version = revision;
        try
        {
            await QueueSave();
            if (version != revision) return;
            dirty = false;
            foreach (var p in Tabs.Items.Cast<Page>()) p.BodyDirty = false;
            foreach (var p in closed.Concat(trash))
            {
                p.BodyDirty = false;
                p.Editor = null!;
                p.Title = null!;
            }
            ShowState();
        }
        catch (Exception ex)
        {
            if (version == revision) Status.Text = "草稿保存失败，Ctrl+S 重试  " + ex.Message;
        }
    }

    /// <summary>手动保存才允许写回来源。写入期间的新输入保留为下一次待提交内容。</summary>
    private async Task SaveCurrent()
    {
        if (writing || Current.IsExtension || Current.Editor.IsReadOnly) return;
        var page = Current;
        if (page.Data.Source is not { } source) { await Save(); return; }
        writing = true;
        var text = page.Editor.Text;
        try
        {
            var updated = await Task.Run(() => source.Write(text));
            page.Data = page.Data with { Source = updated, Modified = page.Editor?.Text != text };
            Changed();
            await Save();
        }
        catch (Exception ex)
        {
            await Save();
            FlowDialog.Show(this, "未能写回原文件，可用 Ctrl+Shift+S 导出副本。\n" + ex.Message, "FlowNote");
        }
        finally { writing = false; }
    }

    /// <summary>退出时等待最后的本地快照，绝不自动覆盖外部文件。</summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (libraryBusy)
        {
            e.Cancel = true;
            return;
        }
        if (writing)
        {
            e.Cancel = true;
            Status.Text = "正在写回原文件，请稍后退出";
            return;
        }
        if (!dirty) return;
        revision++;
        try { QueueSave().GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            e.Cancel = true;
            FlowDialog.Show(this, "保存失败，请导出后重试。\n" + ex.Message);
        }
    }

    /// <summary>新建时避开已有的未命名编号。</summary>
    private void Create(object sender, RoutedEventArgs e)
    {
        if (ExtensionPage.Visibility == Visibility.Visible) SetMenu(false);
        string name = "未命名";
        for (int i = 2; Tabs.Items.Cast<Page>().Any(p => p.Name == name); i++) name = $"未命名 {i}";
        var category = MenuPage.IsVisible ? (Categories.SelectedItem as Category)?.Folder : null;
        Tabs.Items.Add(new Page(new(Guid.NewGuid(), name, Category: category ?? ""), ""));
        Tabs.SelectedIndex = Tabs.Items.Count - 1;
        Changed();
        FocusTitle();
    }

    /// <summary>新建或按 F2 时选中当前标题，直接输入即可替换默认名称。</summary>
    private void FocusTitle()
    {
        if (Current.IsExtension) return;
        TitleHost.UpdateLayout();
        Current.Title.Focus();
        Current.Title.SelectAll();
    }

    /// <summary>关闭只移出标签栏，不删除正文，最近关闭按后进先出恢复。</summary>
    private void CloseTab(object sender, RoutedEventArgs e) =>
        RemovePage((sender as Button)?.DataContext as Page ?? Current, closed);

    /// <summary>关闭与移入回收站分别保留状态，最后一页离开时补空白页。</summary>
    private void RemovePage(Page page, List<Page> destination)
    {
        if (page.ExtensionContent is FeedView feed) _ = feed.StopAsync();
        if (!page.IsExtension) destination.Insert(0, page);
        var index = Tabs.SelectedIndex;
        Tabs.Items.Remove(page);
        if (!OpenNotes.Any()) Create(this, new RoutedEventArgs());
        else if (Tabs.SelectedIndex < 0) Tabs.SelectedIndex = Math.Min(index, Tabs.Items.Count - 1);
        if (!page.IsExtension) Changed();
        else RefreshCount();
    }

    /// <summary>恢复指定旧页，保留草稿身份和原文件冲突检测信息。</summary>
    private void Restore(Page page)
    {
        if (ExtensionPage.Visibility == Visibility.Visible) SetMenu(false);
        closed.Remove(page);
        trash.Remove(page);
        if (page.Pinned) Tabs.Items.Insert(PinnedCount, page);
        else Tabs.Items.Add(page);
        Tabs.SelectedItem = page;
        Changed();
    }

    /// <summary>按需列出可恢复的草稿和历史正文，仅明确删除时进入回收站。</summary>
    private void ShowHistory(object sender, RoutedEventArgs e)
    {
        if (Current.IsExtension) return;
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var group in new[] { closed, trash })
        {
            var section = new MenuItem { Header = group == closed ? "最近关闭" : "回收站",
                InputGestureText = group == closed ? "Ctrl+Shift+T" : group.Count.ToString(), IsEnabled = group.Count > 0 };
            foreach (var page in group)
            {
                var item = new MenuItem { Header = page.Name.Replace("_", "__"), ToolTip = page.Data.Source?.Path };
                item.Click += (_, _) => Restore(page);
                section.Items.Add(item);
            }
            menu.Items.Add(section);
        }
        var versions = new MenuItem { Header = "历史版本", InputGestureText = "打开为新草稿" };
        var current = Current;
        try
        {
            foreach (var file in store.History(current.Data.Id))
            {
                var item = new MenuItem { Header = File.GetLastWriteTime(file).ToString("yyyy-MM-dd HH:mm:ss") };
                item.Click += (_, _) =>
                {
                    try { Restore(new Page(new(Guid.NewGuid(), current.Name + " 历史副本"), File.ReadAllText(file))); }
                    catch (Exception error) { FlowDialog.Show(this, "无法载入历史版本：" + error.Message); }
                };
                versions.Items.Add(item);
            }
        }
        catch (Exception error) { Status.Text = "无法读取历史版本：" + error.Message; }
        versions.IsEnabled = versions.Items.Count > 0;
        menu.Items.Add(versions);
        menu.Items.Add(new Separator());
        var delete = new MenuItem { Header = "将当前草稿移到回收站", Foreground = new SolidColorBrush(Color.FromRgb(174, 59, 48)) };
        delete.Click += (_, _) =>
        {
            if (FlowDialog.Ask(this, $"将“{current.Name}”移到回收站？磁盘原件不受影响。", "移到回收站"))
                RemovePage(current, trash);
        };
        menu.Items.Add(delete);
        menu.IsOpen = true;
    }

    /// <summary>打开后关联原件，自动保存仍只写本地草稿。</summary>
    private async void Import(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "文本文件|*.txt;*.md;*.log|所有文件|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        await OpenNote(dialog.FileName);
    }

    /// <summary>同路径优先定位已有标签，已关闭的未提交草稿优先恢复。</summary>
    private async Task OpenNote(string path)
    {
        opening++;
        try
        {
            var (source, text) = await SourceFile.Open(path);
            var existing = Tabs.Items.Cast<Page>().Concat(closed).FirstOrDefault(p =>
                string.Equals(p.Data.Source?.Path, source.Path, StringComparison.OrdinalIgnoreCase));
            if (existing != null && (existing.Data.Modified || existing.Data.Source == source))
            {
                if (closed.Contains(existing)) Restore(existing);
                else
                {
                    Tabs.SelectedItem = existing;
                    if (EditorPage.Visibility != Visibility.Visible) SetMenu(false);
                }
                if (existing.Data.Source != source)
                    FlowDialog.Show(this, "磁盘内容已变化，已保留草稿。请先导出草稿，再将草稿移到回收站并重新打开原件。");
                return;
            }
            Restore(new Page(new(Guid.NewGuid(), Path.GetFileName(path), source), text));
        }
        catch (Exception ex) { FlowDialog.Show(this, "打开失败，请检查文件和编码。\n" + ex.Message); }
        finally { opening--; }
    }

    /// <summary>仅在用户选择导出路径后写入 UTF-8 文件，不绑定后续自动保存。</summary>
    private void Export(object sender, RoutedEventArgs e)
    {
        if (Current.IsExtension || Current.Editor.IsReadOnly) return;
        var dialog = new SaveFileDialog { FileName = Current.Name, Filter = "文本文件|*.txt|Markdown|*.md|所有文件|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        if (string.Equals(dialog.FileName, Current.Data.Source?.Path, StringComparison.OrdinalIgnoreCase))
        {
            _ = SaveCurrent();
            return;
        }
        try { File.WriteAllText(dialog.FileName, Current.Editor.Text); }
        catch (Exception ex) { FlowDialog.Show(this, "导出失败。\n" + ex.Message); }
    }

    /// <summary>设置入口显示当前实际正文目录，并提供迁移选项。</summary>
    private void Settings(object sender, RoutedEventArgs e)
    {
        var menu = SettingsMenu((Button)sender);
        menu.IsOpen = true;
    }

    /// <summary>每次打开读取实际存储目录，保留备份开关仅对本次设置生效。</summary>
    public ContextMenu SettingsMenu(Button target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.MinWidth = 306;
        menu.HorizontalOffset = -184;
        menu.VerticalOffset = -6;
        var details = new StackPanel();
        details.Children.Add(new TextBlock { Text = "笔记存储位置", Foreground = new SolidColorBrush(Color.FromRgb(31,34,32)), FontWeight = FontWeights.SemiBold });
        details.Children.Add(new TextBlock { Text = store.NotesFolder, MaxWidth = 262, TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(104,111,105)), FontSize = 12, LineHeight = 18, Margin = new Thickness(0,5,0,0) });
        menu.Items.Add(new MenuItem { IsEnabled = false, Header = details });
        menu.Items.Add(new Separator());
        var backup = new MenuItem { Header = "保留旧库备份", IsCheckable = true, StaysOpenOnClick = true };
        menu.Items.Add(backup);
        var change = new MenuItem { Header = "更改存储位置", InputGestureText = "选择文件夹…" };
        change.Click += async (_, _) => await ChangeStorage(backup.IsChecked);
        menu.Items.Add(change);
        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = "扩展管理" };
        manage.Click += ShowExtensions;
        menu.Items.Add(manage);
        return menu;
    }

    /// <summary>阻止迁移与打开、写回或退出交叠，待所有自动保存完成后再切换存储实例。</summary>
    private async Task ChangeStorage(bool keepBackup)
    {
        if (writing || opening > 0)
        {
            FlowDialog.Show(this, "请等待文件操作完成后再切换目录。");
            return;
        }
        var picker = new OpenFolderDialog { Title = "选择存储位置，将在其中新建 FlowNote 文件夹" };
        if (picker.ShowDialog(this) != true) return;
        var target = Path.Combine(picker.FolderName, "FlowNote");
        if (string.Equals(target, store.Root, StringComparison.OrdinalIgnoreCase)) return;
        if (Directory.Exists(target) || File.Exists(target))
        {
            FlowDialog.Show(this, $"目标已存在，请另选目录。\n{target}");
            return;
        }
        var action = keepBackup ? "保留旧库作为备份。" : "校验成功后删除旧库中已迁移的文件。如需备份，请取消并在设置中勾选「保留旧库备份」。";
        if (!FlowDialog.Ask(this, $"原位置：{store.NotesFolder}\n新位置：{Path.Combine(target, "Notes")}\n\n将迁移草稿、历史和回收站。{action}\n外部原件不移动。继续吗？", "更改存储位置")) return;

        libraryBusy = true;
        IsEnabled = false;
        try
        {
            await Save();
            if (dirty) throw new IOException("当前草稿尚未保存，请重试。");
            Status.Text = "正在复制并校验笔记…";
            var previous = store.Root;
            store = await Task.Run(() => store.Relocate(target, keepBackup));
            Status.Text = "●  已切换笔记存储位置";
            if (store.RetainedFiles > 0)
                FlowDialog.Show(this, $"已启用新库。旧库有 {store.RetainedFiles} 个文件因占用、内容变化或保护规则保留。\n{previous}", "迁移完成");
        }
        catch (Exception ex)
        {
            Status.Text = "存储位置未切换";
            FlowDialog.Show(this, "仍使用原目录。\n" + ex.Message, "更改存储位置");
        }
        finally
        {
            libraryBusy = false;
            IsEnabled = true;
            Current.Editor?.Focus();
        }
    }

    private string? noteFolder;

    /// <summary>从标签栏与最近关闭列表选择笔记，回收站内容必须先恢复。</summary>
    private async void Merge(object sender, RoutedEventArgs e) => await MergeNotes([]);

    /// <summary>合并前提交待保存的正文及完成标记，成功时新建独立草稿，不继承来源绑定。</summary>
    private async Task MergeNotes(string[] paths)
    {
        if (libraryBusy || writing || opening > 0)
        {
            FlowDialog.Show(this, "请等待当前文件操作完成后再合并。");
            return;
        }
        await Save();
        if (dirty)
        {
            FlowDialog.Show(this, "当前笔记尚未保存，请保存后再合并。");
            return;
        }
        var candidates = paths.Length > 0
            ? paths.Select(path => new MergeItem(Path.GetFileNameWithoutExtension(path), path, null) { Selected = true })
            : OpenNotes.Concat(closed).Select(p => new MergeItem(p.Name,
                (closed.Contains(p) ? "最近关闭 · " : "已打开 · ") + store.BodyPath(p.Data.Id), p.Data)
                { Selected = p == Current });
        var dialog = new MergeDialog(this, candidates);
        if (dialog.ShowDialog() != true) return;
        var selected = dialog.Selection;
        var titles = dialog.WithTitles;
        var title = dialog.NewTitle;
        var recycle = dialog.KeepOriginals ? Array.Empty<Guid>() :
            selected.Where(i => i.Note != null).Select(i => i.Note!.Id).ToArray();
        libraryBusy = true;
        IsEnabled = false;
        try
        {
            Status.Text = "正在合并笔记…";
            var merged = await Task.Run(async () =>
            {
                var result = await MergeDialog.CombineAsync(store, selected, titles);
                return store.SaveMerge(title, result, recycle);
            });
            // 索引提交后先选中新页，再移除来源，避免全部选中时额外创建空白标签。
            var originals = Tabs.Items.Cast<Page>().Concat(closed).Where(p => recycle.Contains(p.Data.Id)).ToArray();
            var page = new Page(merged);
            Tabs.Items.Add(page);
            Tabs.SelectedItem = page;
            foreach (var original in originals)
            {
                Tabs.Items.Remove(original);
                closed.Remove(original);
            }
            trash.InsertRange(0, originals);
            RefreshCount();
        }
        catch (Exception ex)
        {
            ShowState();
            FlowDialog.Show(this, "无法合并所选笔记，原件未改动。\n" + ex.Message, "合并笔记");
        }
        finally
        {
            libraryBusy = false;
            IsEnabled = true;
            Current.Editor?.Focus();
        }
    }

    /// <summary>区分打开外部原件与导入独立笔记，当前笔记库不参与扫描。</summary>
    private async void Organize(object sender, RoutedEventArgs e)
    {
        if (writing || opening > 0 || libraryBusy)
        {
            FlowDialog.Show(this, "请等待文件操作完成后再整理。");
            return;
        }
        if (noteFolder == null)
        {
            var picker = new OpenFolderDialog { Title = "选择笔记目录（包含子目录）" };
            if (picker.ShowDialog(this) != true) return;
            noteFolder = picker.FolderName;
        }
        var browser = new NoteBrowser(this, noteFolder, store.NotesFolder);
        browser.ShowDialog();
        noteFolder = browser.DirectoryPath;
        if (browser.SelectedPath is string path) await OpenNote(path);
        else if (browser.MergePaths.Length > 0) await MergeNotes(browser.MergePaths);
        else if (browser.ImportPaths.Length > 0) await ImportBatch(browser.ImportPaths, browser.KeepOriginal);
    }

    /// <summary>批量导入前清空待写队列，成功后只加载首个新标签的正文。</summary>
    private async Task ImportBatch(string[] paths, bool keepOriginal)
    {
        libraryBusy = true;
        IsEnabled = false;
        try
        {
            await Save();
            if (dirty) throw new IOException("当前草稿尚未保存，请先重试保存。");
            Status.Text = $"正在导入 {paths.Length} 个文件…";
            var result = await Task.Run(() => store.ImportSelectedAsync(paths, keepOriginal));
            int first = Tabs.Items.Count;
            foreach (var entry in result.Added) Tabs.Items.Add(new Page(entry));
            if (result.Added.Count > 0) Tabs.SelectedIndex = first;
            else ShowState();
            var summary = $"导入 {result.Added.Count} 个，跳过 {result.Skipped} 个，失败 {result.Errors.Count} 个。";
            summary += $"\n已移动 {result.Moved} 个，已导入并保留原件 {result.Added.Count - result.Moved} 个。";
            FlowDialog.Show(this, $"{summary}\n{store.NotesFolder}\n" + string.Join("\n", result.Errors.Concat(result.Retained).Take(5)), "整理结果");
        }
        catch (Exception ex)
        {
            Status.Text = "导入未完成";
            FlowDialog.Show(this, "请检查原文件及笔记目录中的副本。\n" + ex.Message, "导入失败");
        }
        finally
        {
            libraryBusy = false;
            IsEnabled = true;
            Current.Editor?.Focus();
        }
    }

    /// <summary>处理文档快捷键，保留文本框原生编辑操作。</summary>
    private async void Shortcut(object sender, KeyEventArgs e)
    {
        if (pressedTab != null)
        {
            if (e.Key == Key.Escape) ResetTabGesture();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.M && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            ToggleMenu(this, e);
            return;
        }
        if (ExtensionPage.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { SetMenu(false); e.Handled = true; }
            return;
        }
        if (MenuPage.Visibility == Visibility.Visible)
        {
            // 菜单内不让关闭、改名等快捷键误操作隐藏的编辑页。
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                SetMenu(false);
                return;
            }
            if (e.Key == Key.Enter && (MenuSearch.IsKeyboardFocusWithin || MenuNotes.IsKeyboardFocusWithin))
            {
                e.Handled = true;
                var row = (Keyboard.FocusedElement as FrameworkElement)?.DataContext as MenuRow
                    ?? MenuNotes.SelectedItem as MenuRow ?? MenuNotes.Items.Cast<MenuRow>().FirstOrDefault();
                if (row != null) NavigateTo(row);
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.Control || e.Key is not (Key.N or Key.O)) return;
        }
        if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            FocusTitle();
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control && Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift)) return;
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        e.Handled = true;
        switch (e.Key)
        {
            case Key.N when !shift: Create(this, e); break;
            case Key.O when !shift: Import(this, e); break;
            case Key.W when !shift: CloseTab(this, e); break;
            case Key.W when shift: CloseAllTabs(this, e); break;
            case Key.S when shift: Export(this, e); break;
            case Key.S: await SaveCurrent(); break;
            case Key.T when shift:
                if (closed.Count > 0) Restore(closed[0]);
                break;
            case Key.Tab:
                int count = Tabs.Items.Count;
                Tabs.SelectedIndex = (Tabs.SelectedIndex + count + (shift ? -1 : 1)) % count;
                break;
            default: e.Handled = false; break;
        }
    }
}




