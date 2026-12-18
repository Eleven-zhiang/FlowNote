using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace FlowNote;

public partial class NoteBrowser : Window
{
    private LocalNote[] notes = [];
    private readonly string? destination;
    public string[] ImportPaths { get; private set; } = [];
    public string[] MergePaths { get; private set; } = [];
    public bool KeepOriginal => KeepSource.IsChecked == true;
    private int generation;
    public string DirectoryPath { get; private set; }
    public string? SelectedPath { get; private set; }

    /// <summary>首次打开时复用主窗口样式，仅在当前进程内记住目录。</summary>
    public NoteBrowser(Window owner, string folder, string? destination = null)
    {
        this.destination = destination;
        DirectoryPath = folder;
        Owner = owner;
        Resources[typeof(Button)] = owner.Resources[typeof(Button)];
        InitializeComponent();
        Destination.Text = "导入到  " + destination;
        Destination.ToolTip = destination;
    }

    /// <summary>切换范围需显式选择，取消时保留当前结果。</summary>
    private void Choose(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { InitialDirectory = DirectoryPath };
        if (picker.ShowDialog(this) != true) return;
        DirectoryPath = picker.FolderName;
        Scan(sender, e);
    }

    /// <summary>刷新时在后台读取元数据，旧请求不得覆盖新目录。</summary>
    private async void Scan(object sender, RoutedEventArgs e)
    {
        var id = ++generation;
        var folder = DirectoryPath;
        Folder.Text = folder;
        notes = [];
        ImportButton.IsEnabled = false;
        MergeButton.IsEnabled = false;
        Results.ItemsSource = null;
        Summary.Text = "正在查找 TXT 文件…";
        Query.Focus();
        try
        {
            var found = await Task.Run(() => NoteOrganizer.Scan(folder, destination));
            if (id != generation || !IsVisible) return;
            notes = found;
            Filter(sender, e);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (id == generation) Summary.Text = "读取失败，请切换目录：" + ex.Message;
        }
    }

    /// <summary>保留最新优先顺序并按修改日分组，默认选中首个匹配项方便回车打开。</summary>
    private void Filter(object sender, RoutedEventArgs e)
    {
        Hint.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var matches = NoteOrganizer.Filter(notes, Query.Text).ToList();
        var view = new ListCollectionView(matches);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LocalNote.Day)));
        Results.ItemsSource = view;
        if (matches.Count > 0)
        {
            Results.SelectedIndex = 0;
            Results.ScrollIntoView(matches[0]);
        }
        UpdateCount(sender, e);
    }

    /// <summary>勾选独立于打开行，搜索隐藏的已选项也计入总数。</summary>
    private void UpdateCount(object sender, RoutedEventArgs e)
    {
        int count = notes.Count(n => n.Chosen);
        Summary.Text = $"匹配 {Results.Items.Count} 个 · 已选 {count} 个";
        ImportButton.IsEnabled = count > 0;
        MergeButton.IsEnabled = count >= 2;
    }

    /// <summary>合并和移动导入分开返回，合并永远不删除外部原件。</summary>
    private void MergeSelected(object sender, RoutedEventArgs e)
    {
        MergePaths = notes.Where(n => n.Chosen).Select(n => n.FullPath).ToArray();
        if (MergePaths.Length >= 2) DialogResult = true;
    }

    /// <summary>仅勾选本次搜索结果，不扩大到过滤掉的文件。</summary>
    private void SelectMatches(object sender, RoutedEventArgs e)
    {
        foreach (var note in Results.Items.Cast<LocalNote>()) note.Chosen = true;
        UpdateCount(sender, e);
    }

    /// <summary>清空跨搜索保留的勾选，不改动磁盘。</summary>
    private void ClearSelection(object sender, RoutedEventArgs e)
    {
        foreach (var note in notes) note.Chosen = false;
        UpdateCount(sender, e);
    }

    /// <summary>双击复选框不应触发整行的打开操作。</summary>
    private void KeepBrowsing(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>明确确认勾选范围后才交给主窗口，取消保留当前选择。</summary>
    private void ImportSelected(object sender, RoutedEventArgs e)
    {
        var selected = notes.Where(n => n.Chosen).Select(n => n.FullPath).ToArray();
        if (selected.Length == 0) return;
        int hidden = selected.Length - Results.Items.Cast<LocalNote>().Count(n => n.Chosen);
        var extra = hidden > 0 ? $"（含被筛选隐藏的 {hidden} 个）" : "";
        var mode = KeepOriginal ? "复制并保留原文件。" : "移动模式：校验通过后删除原文件。";
        if (!FlowDialog.Ask(this, $"将 {selected.Length} 个文件{extra}导入到以下目录？\n{destination}\n\n{mode}\n同名自动编号，跳过或失败的文件保留原件。", "导入独立笔记")) return;
        ImportPaths = selected;
        DialogResult = true;
    }

    /// <summary>选定文件后仅返回路径，由主窗口沿用原有打开逻辑。</summary>
    private void Open(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not LocalNote note) return;
        SelectedPath = note.FullPath;
        DialogResult = true;
    }

    /// <summary>浏览时支持回车打开和 Esc 返回，按钮保留原有键盘行为。</summary>
    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.Enter && (Query.IsKeyboardFocusWithin || Results.IsKeyboardFocusWithin))
        {
            e.Handled = true;
            Open(sender, e);
        }
    }
}

