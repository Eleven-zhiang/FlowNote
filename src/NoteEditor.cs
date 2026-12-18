using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace FlowNote;

public record CompletedRange(int Start, int Length);

public sealed class NoteEditor : RichTextBox
{
    private static readonly SolidColorBrush Done = new(Color.FromRgb(139, 146, 142));
    private readonly string original;
    private readonly string initial;
    private string? cached;

    /// <summary>以纯文本加载笔记，仅从库索引恢复已完成区间，不解析外部富文本。</summary>
    public NoteEditor(string body, CompletedRange[]? ranges = null)
    {
        original = body;
        IsUndoEnabled = false;
        AcceptsTab = true;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        FontSize = 16;
        Document.PagePadding = new Thickness(2, 0, 2, 0);
        Document.LineHeight = 27;
        Document.Resources[typeof(Paragraph)] = new Style(typeof(Paragraph))
        {
            Setters = { new Setter(Block.MarginProperty, new Thickness(0)) }
        };
        new TextRange(Document.ContentStart, Document.ContentEnd).Text = body;
        initial = PlainText();
        RestoreColors(ranges);
        IsUndoEnabled = true;
        DataObject.AddPastingHandler(this, PastePlain);
        TextChanged += (_, _) => cached = null;
        var menu = new ContextMenu();
        var mark = new MenuItem { Header = "标记完成" };
        var clear = new MenuItem { Header = "取消完成" };
        mark.Click += (_, _) => SetCompleted(true);
        clear.Click += (_, _) => SetCompleted(false);
        menu.Opened += (_, _) => mark.IsEnabled = clear.IsEnabled = !Selection.IsEmpty && !IsReadOnly;
        menu.Items.Add(mark);
        menu.Items.Add(clear);
        menu.Items.Add(new Separator());
        foreach (var (label, command, shortcut) in new[] { ("剪切", ApplicationCommands.Cut, "Ctrl+X"),
            ("复制", ApplicationCommands.Copy, "Ctrl+C"), ("粘贴", ApplicationCommands.Paste, "Ctrl+V"),
            ("全选", ApplicationCommands.SelectAll, "Ctrl+A") })
            menu.Items.Add(new MenuItem { Header = label, InputGestureText = shortcut, Command = command, CommandTarget = this });
        ContextMenu = menu;
    }

    /// <summary>加载或重排后按更新的文本位置恢复灰色标记。</summary>
    private void RestoreColors(CompletedRange[]? ranges)
    {
        if (ranges != null)
        {
            // 着色会拆分 Run，必须先按纯文本定位所有选区，再让 WPF 跟踪位置变化。
            var targets = new List<TextRange>();
            int first = 0;
            foreach (var (run, start) in Runs())
            {
                int end = start + run.Text.Length;
                var origin = run.ContentStart;
                while (first < ranges.Length && ranges[first].Start + ranges[first].Length <= start) first++;
                for (int i = first; i < ranges.Length && ranges[i].Start < end; i++)
                {
                    var range = ranges[i];
                    int a = Math.Max(range.Start, start);
                    int b = Math.Min(range.Start + range.Length, end);
                    if (a >= b) continue;
                    var left = origin.GetPositionAtOffset(a - start);
                    var right = origin.GetPositionAtOffset(b - start);
                    if (left != null && right != null)
                        targets.Add(new TextRange(left, right));
                }
            }
            foreach (var target in targets) target.ApplyPropertyValue(TextElement.ForegroundProperty, Done);
        }
    }

    /// <summary>提取正文时排除 WPF 自动附加的末尾段落符，纯格式修改保持原换行。</summary>
    private string PlainText()
    {
        var value = new TextRange(Document.ContentStart, Document.ContentEnd).Text;
        return value.EndsWith("\r\n", StringComparison.Ordinal) ? value[..^2] : value;
    }

    public string Text
    {
        get
        {
            var value = cached ??= PlainText();
            return value == initial ? original : value;
        }
        set => new TextRange(Document.ContentStart, Document.ContentEnd).Text = value;
    }

    /// <summary>只接受纯文字粘贴，避免网页颜色或图片混入完成标记。</summary>
    private static void PastePlain(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetDataPresent(DataFormats.UnicodeText)) e.FormatToApply = DataFormats.UnicodeText;
        else e.CancelCommand();
    }

    /// <summary>将颜色和行移动合并为一次撤销，部分选中只设置颜色，不拆分句子。</summary>
    public void SetCompleted(bool done)
    {
        if (Selection.IsEmpty || IsReadOnly) return;
        using var change = DeclareChangeBlock();
        int from = new TextRange(Document.ContentStart, Selection.Start).Text.Length;
        int to = from + Selection.Text.Length;
        Selection.ApplyPropertyValue(TextElement.ForegroundProperty, done ? Done : Foreground);
        Selection.Select(Selection.End, Selection.End);
        OrderTasks(from, to, done);
        Selection.ApplyPropertyValue(TextElement.ForegroundProperty, Foreground);
    }

    /// <summary>以硬换行区分任务，刚完成的行排在已有完成项之后，取消时回到未完成区末尾。</summary>
    private void OrderTasks(int from, int to, bool done)
    {
        var text = PlainText();
        var lines = text.Split("\r\n");
        if (lines.Length < 2) return;
        var marks = Completed();
        var groups = new int[lines.Length];
        var starts = new int[lines.Length];
        int offset = 0, mark = 0;
        bool fullLine = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            starts[i] = offset;
            int left = offset + line.Length - line.TrimStart().Length;
            int right = offset + line.TrimEnd().Length;
            if (left < right)
            {
                bool selected = from <= left && to >= right;
                fullLine |= selected;
                bool complete = true;
                for (int j = left; j < right; j++)
                {
                    if (char.IsWhiteSpace(text[j])) continue;
                    while (mark < marks.Length && marks[mark].Start + marks[mark].Length <= j) mark++;
                    if (mark == marks.Length || marks[mark].Start > j) { complete = false; break; }
                }
                groups[i] = complete ? (selected && done ? 2 : 1) : 0;
            }
            offset += line.Length + 2;
        }
        if (!fullLine) return;
        // 末尾空行不参与排序，避免改变文件尾部换行。
        for (int i = lines.Length - 1; i >= 0 && string.IsNullOrWhiteSpace(lines[i]); i--) groups[i] = 3;
        var order = Enumerable.Range(0, lines.Length).OrderBy(i => groups[i]).ToArray();
        if (order.SequenceEqual(Enumerable.Range(0, lines.Length))) return;
        var destinations = new int[lines.Length];
        offset = 0;
        foreach (int i in order)
        {
            destinations[i] = offset;
            offset += lines[i].Length + 2;
        }
        var shifted = new List<CompletedRange>();
        int row = 0;
        foreach (var span in marks)
        {
            while (row + 1 < lines.Length && starts[row + 1] <= span.Start) row++;
            shifted.Add(span with { Start = destinations[row] + span.Start - starts[row] });
        }
        var whole = new TextRange(Document.ContentStart, Document.ContentEnd);
        whole.Text = string.Join("\r\n", order.Select(i => lines[i]));
        whole.ClearAllProperties();
        RestoreColors(shifted.OrderBy(r => r.Start).ToArray());
        CaretPosition = Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
    }

    /// <summary>按纯文本偏移枚举字符段，跨段落换行按 WPF 的 CRLF 长度计算。</summary>
    private IEnumerable<(Run Run, int Start)> Runs()
    {
        int offset = 0;
        var pointer = Document.ContentStart;
        while (pointer != null)
        {
            if (pointer.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart)
            {
                var element = pointer.GetAdjacentElement(LogicalDirection.Forward);
                if (element is Run run)
                {
                    yield return (run, offset);
                    offset += run.Text.Length;
                }
                else if (element is LineBreak) offset += 2;
            }
            if (pointer.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementEnd &&
                pointer.Parent is Paragraph) offset += 2;
            pointer = pointer.GetNextContextPosition(LogicalDirection.Forward);
        }
    }

    /// <summary>保存时从实际文字颜色提取完成范围，编辑增删后无需手工平移位置。</summary>
    public CompletedRange[] Completed() => Runs()
        .Where(r => r.Run.Text.Length > 0 && r.Run.Foreground is SolidColorBrush brush && brush.Color == Done.Color)
        .Select(r => new CompletedRange(r.Start, r.Run.Text.Length)).ToArray();
}

