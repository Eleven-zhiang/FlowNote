
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FlowNote;

internal sealed record FeedOptions(string Query, int Frequency = 1, bool Monochrome = false);
internal sealed record FeedResult(string[][]? Rows, string? Error);

public partial class FeedView : UserControl
{
    private readonly ExtensionDefinition extension;
    private readonly string optionsFile;
    private readonly Regex? itemPattern;
    private FeedOptions options;
    private bool active;
    private Task refresh = Task.CompletedTask;
    private CancellationTokenSource? cancellation;
    private string[][] rows = [];

    /// <summary>按需创建扩展视图，读取独立配置。创建视图本身不启动进程。</summary>
    internal FeedView(ExtensionDefinition extension, string optionsFile)
    {
        this.extension = extension;
        this.optionsFile = optionsFile;
        var manifest = extension.Manifest;
        if (manifest.ItemPattern != null)
            itemPattern = new Regex(@"\A(?:" + manifest.ItemPattern + @")\z",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
        options = new(manifest.Default);
        try
        {
            if (JsonSerializer.Deserialize<FeedOptions>(ExtensionManager.ReadSmallText(optionsFile))
                is { Query: { Length: <= 320 }, Frequency: >= 0 and <= 2 } saved)
                options = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        InitializeComponent();
        Heading.Text = manifest.Title;
        SourceLabel.Text = manifest.Source;
        Help.Text = manifest.Hint;
        Query.Text = options.Query;
        Frequency.SelectedIndex = options.Frequency;
        Monochrome.Visibility = manifest.SignedColors ? Visibility.Visible : Visibility.Collapsed;
        Monochrome.IsChecked = options.Monochrome;
        Frequency.SelectionChanged += (_, _) =>
        {
            if (Frequency.SelectedIndex == options.Frequency) return;
            if (Save(options with { Frequency = Frequency.SelectedIndex })) Restart();
            else
            {
                // 保存失败后保持既有刷新设置。
                if (Frequency.SelectedIndex != options.Frequency) Frequency.SelectedIndex = options.Frequency;
            }
        };
        Monochrome.Click += (_, _) =>
        {
            if (Save(options with { Monochrome = Monochrome.IsChecked == true })) RenderTable();
            else Monochrome.IsChecked = options.Monochrome;
        };
        RenderTable();
    }

    /// <summary>配置入口聚焦自选输入框。</summary>
    internal void FocusOptions() => Query.Focus();

    /// <summary>可见性和用户暂停偏好变化时，只切换一次刷新循环。</summary>
    internal void SetActivity(bool value)
    {
        if (active == value) return;
        active = value;
        Restart();
    }

    /// <summary>关闭标签后取消正在执行的请求，并允许更新流程等待进程退出。</summary>
    internal Task StopAsync()
    {
        SetActivity(false);
        return refresh;
    }

    /// <summary>保留排序与已显示的报价，颜色模式改变时只重绘表格。</summary>
    private void RenderTable()
    {
        Table.Children.Clear();
        Table.Children.Add(CreateRow(extension.Manifest.Columns, true));
        foreach (var row in rows) Table.Children.Add(CreateRow(row, false));
    }

    /// <summary>取数失败保留上次报价，表格统一使用纯文本，颜色只辅助识别正负方向。</summary>
    private Border CreateRow(string[] cells, bool heading)
    {
        var grid = new Grid();
        for (int i = 0; i < cells.Length; i++)
        {
            bool signed = !heading && extension.Manifest.SignedColors && !options.Monochrome && i is 2 or 3;
            var color = heading ? "#68736C" : signed && cells[i].StartsWith('+') ? "#B43430"
                : signed && cells[i].StartsWith('-') ? "#12745B" : "#202220";
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(i == 0 ? 1.4 : 1, GridUnitType.Star) });
            var label = new TextBlock
            {
                Text = cells[i], TextAlignment = i == 0 ? TextAlignment.Left : TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = heading ? null : cells[i], FontSize = heading ? 12 : 14,
                Foreground = (Brush)new BrushConverter().ConvertFromString(color)!
            };
            Grid.SetColumn(label, i);
            grid.Children.Add(label);
        }
        return new Border
        {
            Child = grid, Padding = new Thickness(12, heading ? 9 : 12, 12, heading ? 9 : 12),
            Background = heading ? new SolidColorBrush(Color.FromRgb(245, 247, 246)) : Brushes.White,
            BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = new SolidColorBrush(Color.FromRgb(233, 234, 232))
        };
    }

    /// <summary>手动刷新只使用已保存的列表。</summary>
    private void Refresh(object sender, RoutedEventArgs e) => Restart();

    /// <summary>允许按回车保存自选，拦截该键避免交给主窗口。</summary>
    private void EnterQuery(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Apply(sender, e);
    }

    /// <summary>本地验证并保存自选，离线时也可添加、删除和清空。</summary>
    private void Apply(object sender, RoutedEventArgs e)
    {
        var query = Query.Text.Trim();
        if (itemPattern != null)
        {
            var items = query.Split([' ', ',', '，', '\t'], StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (items.Length > 30 || items.Any(item => !itemPattern.IsMatch(item)))
            {
                Message.Text = "最多可保存 30 项，请检查输入格式。";
                return;
            }
            query = string.Join(' ', items);
        }
        if (!Save(options with { Query = query })) return;
        Query.Text = query;
        rows = [];
        RenderTable();
        Restart();
    }

    /// <summary>写入独立配置文件，只有提交成功才更新内存状态。</summary>
    private bool Save(FeedOptions next)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(optionsFile)!);
            File.WriteAllText(optionsFile + ".tmp", JsonSerializer.Serialize(next));
            File.Move(optionsFile + ".tmp", optionsFile, true);
            options = next;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message.Text = "配置未保存 · " + ex.Message;
            return false;
        }
    }

    /// <summary>取消上一轮并排队等待清理结束，快速切页或刷新也只会同时启动一个进程。</summary>
    private void Restart()
    {
        cancellation?.Cancel();
        if (!active) return;
        if (options.Query.Length == 0 && itemPattern != null)
        {
            Message.Text = "还没有自选，输入代码后保存。";
            return;
        }
        var request = new CancellationTokenSource();
        cancellation = request;
        refresh = RefreshLoop(refresh, options, request);
    }

    /// <summary>只在扩展活跃期间取数，单次请求超时不会停止后续定时刷新。</summary>
    private async Task RefreshLoop(Task previous, FeedOptions requestOptions, CancellationTokenSource request)
    {
        using (request)
        try
        {
            await previous;
            while (!request.IsCancellationRequested)
            {
                Message.Text = "正在更新…";
                try
                {
                    var result = await Task.Run(() => Fetch(requestOptions.Query, request.Token), request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    if (result.Rows is { Length: > 0 and <= 30 } next &&
                        next.All(row => row != null && row.Length == extension.Manifest.Columns.Length &&
                            row.All(cell => cell is { Length: <= 160 })))
                    {
                        rows = next;
                        RenderTable();
                        Message.Text = $"● 已更新 {DateTime.Now:HH:mm:ss}    {rows.Length} 项";
                    }
                    else Message.Text = result.Error is { Length: > 0 and <= 160 } ? result.Error : "返回的行情格式无效。";
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or JsonException or OperationCanceledException)
                {
                    if (!request.IsCancellationRequested) Message.Text = "扩展未响应或不可用，请稍后刷新。";
                }
                if (requestOptions.Frequency == 0) break;
                await Task.Delay(TimeSpan.FromSeconds(requestOptions.Frequency == 1 ? 60 : 300), request.Token);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (cancellation == request) cancellation = null; }
    }

    /// <summary>独立取数进程通过匿名管道交换纯文本。取消或超时时结束进程并回收资源。</summary>
    private async Task<FeedResult> Fetch(string query, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        token.ThrowIfCancellationRequested();
        var entry = Path.Combine(extension.Folder, extension.Manifest.Executable);
        if ((File.GetAttributes(extension.Folder) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("扩展目录或程序已变更。");
        using var process = Process.Start(new ProcessStartInfo(entry)
        {
            WorkingDirectory = extension.Folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        }) ?? throw new IOException("无法启动扩展程序。");
        using var stop = timeout.Token.Register(() => TryKill(process));
        try
        {
            await process.StandardInput.WriteLineAsync(query.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            var buffer = new char[4096];
            var output = new StringBuilder();
            int read;
            while ((read = await process.StandardOutput.ReadAsync(buffer.AsMemory(), timeout.Token)) != 0)
            {
                if (output.Length + read > 64 * 1024) throw new IOException("扩展输出超出限制。");
                output.Append(buffer, 0, read);
            }
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) throw new IOException("扩展异常退出。");
            return JsonSerializer.Deserialize<FeedResult>(output.ToString()) ?? new(null, null);
        }
        finally
        {
            TryKill(process);
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { }
        }
    }

    /// <summary>结束本次启动的工作进程，允许它已在取消前自行退出。</summary>
    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }
}
