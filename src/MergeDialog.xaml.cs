using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace FlowNote;

public sealed record MergeItem(string Name, string Detail, Entry? Note)
{
    public bool Selected { get; set; }
}

public sealed record MergedNote(string Text, CompletedRange[] Marks);

public partial class MergeDialog : Window
{
    private readonly ObservableCollection<MergeItem> items;
    public string NewTitle => ResultName.Text.Trim();
    public bool WithTitles => IncludeTitles.IsChecked == true;
    public bool KeepOriginals => KeepNotes.IsChecked == true;
    public MergeItem[] Selection => items.Where(i => i.Selected).ToArray();

    /// <summary>合并前只展示候选项，用户确认后才加载所选正文。</summary>
    public MergeDialog(Window owner, IEnumerable<MergeItem> choices)
    {
        Owner = owner;
        Resources[typeof(Button)] = owner.FindResource(typeof(Button));
        InitializeComponent();
        items = new(choices);
        if (items.All(item => item.Note == null))
        {
            KeepNotes.Visibility = Visibility.Collapsed;
            KeepNotes.IsChecked = true;
            MergeHint.Text = "合并为独立笔记，外部 TXT 文件保留在原位置。";
        }
        Candidates.ItemsSource = items;
        Refresh(this, new RoutedEventArgs());
        Loaded += (_, _) => { ResultName.Focus(); ResultName.SelectAll(); };
    }

    /// <summary>提交前明确告知所选原笔记的去向，取消操作不改变笔记库。</summary>
    private void UpdateHint(object sender, RoutedEventArgs e) =>
        MergeHint.Text = KeepOriginals ? "合并生成新笔记，所选原笔记保留在原位置。" :
            "合并成功后，所选原笔记将移入回收站，可从「历史」恢复。";

    /// <summary>更新选中数量，至少两篇才允许合并。</summary>
    private void Refresh(object sender, RoutedEventArgs e)
    {
        int count = items.Count(i => i.Selected);
        Summary.Text = $"已选 {count} / {items.Count} 篇 · 至少选两篇";
        MergeAction.IsEnabled = count >= 2;
    }

    /// <summary>仅勾选当前候选列表，回收站不参与。</summary>
    private void SelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var item in items) item.Selected = true;
        Candidates.Items.Refresh();
        Refresh(sender, e);
    }

    /// <summary>只重置选择，不清除笔记。</summary>
    private void Clear(object sender, RoutedEventArgs e)
    {
        foreach (var item in items) item.Selected = false;
        Candidates.Items.Refresh();
        Refresh(sender, e);
    }

    /// <summary>调整拼接顺序，首尾处不循环移动。</summary>
    private void Move(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        int index = items.IndexOf((MergeItem)button.DataContext);
        int target = index + (button.Tag as string == "1" ? 1 : -1);
        if (index >= 0 && target >= 0 && target < items.Count) items.Move(index, target);
    }

    /// <summary>标题沿用本地草稿的文件名限制，不接受空标题。</summary>
    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (NewTitle.Length == 0 || NewTitle.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            FlowDialog.Show(this, "请输入有效的笔记标题。");
            return;
        }
        if (Selection.Length >= 2) DialogResult = true;
    }

    /// <summary>统一为编辑器的 CRLF 偏移，按原顺序平移完成区间；外部文件只读，任一读取失败不输出残篇。</summary>
    public static async Task<MergedNote> CombineAsync(DraftStore store, MergeItem[] selected, bool titles)
    {
        if (selected.Length < 2) throw new ArgumentException("至少选择两篇笔记。");
        var body = new StringBuilder();
        var marks = new List<CompletedRange>();
        foreach (var item in selected)
        {
            var text = item.Note is { } entry ? store.Read(entry.Id) :
                (await SourceFile.Open(item.Detail).ConfigureAwait(false)).Text;
            if (body.Length > 0) body.Append("\r\n\r\n");
            if (titles) body.Append(item.Name).Append("\r\n");
            var start = body.Length;
            body.Append(text.ReplaceLineEndings("\r\n"));
            foreach (var mark in item.Note?.Completed ?? [])
                if (mark.Start >= 0 && mark.Length > 0 && mark.Start <= body.Length - start - mark.Length)
                    marks.Add(mark with { Start = mark.Start + start });
        }
        return new(body.ToString(), marks.ToArray());
    }
}
