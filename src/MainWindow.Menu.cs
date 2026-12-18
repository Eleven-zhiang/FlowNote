using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.IO;

namespace FlowNote;

public partial class MainWindow
{
    private sealed record Category(string Name, string Icon, int Count, string? Folder = null)
    {
        public bool IsFolder => Folder != null;
    }
    private Point dragStart;
    private Button? dragButton;
    private MenuRow? dragging;
    private bool deletingNote;

    /// <summary>使用右键命中的标签或列表行，确认前先提交可能改变路径的重命名。</summary>
    private async void DeleteFromMenu(object sender, RoutedEventArgs e)
    {
        if (ItemsControl.ItemsControlFromItemContainer((MenuItem)sender) is not ContextMenu menu ||
            menu.PlacementTarget is not FrameworkElement target) return;
        var page = target.DataContext is MenuRow row ? row.Target : target.DataContext as Page;
        if (page == null || page.IsExtension || libraryBusy || writing || opening > 0) return;
        libraryBusy = true;
        IsEnabled = false;
        try
        {
            await Save();
            if (dirty) throw new IOException("请先保存当前修改，再删除笔记。");
            var path = store.BodyPath(page.Data.Id);
            var message = $"永久删除“{page.Name}”及其历史版本？\n\n{path}\n\n此操作不会进入回收站，无法撤销。";
            if (page.Data.Source != null) message += "\n关联的外部原文件会保留。";
            if (!FlowDialog.Ask(this, message, "永久删除笔记")) return;
            var result = await Task.Run(() => store.DeleteNote(page.Data.Id, path));
            // 磁盘提交成功才移除界面记录，其他标签保留原编辑器和撤销历史。
            var category = Categories.SelectedItem as Category;
            int index = Categories.SelectedIndex;
            deletingNote = true;
            closed.Remove(page);
            trash.Remove(page);
            if (Tabs.Items.Contains(page)) Tabs.Items.Remove(page);
            if (!OpenNotes.Any()) Tabs.Items.Insert(0, new Page(result.State.Open[0]));
            Tabs.SelectedItem = OpenNotes.ElementAt(result.State.Selected);
            RefreshCount();
            if (MenuPage.Visibility == Visibility.Visible) ReloadCategories(index, category?.Folder);
            if (result.Remaining.Count > 0)
                FlowDialog.Show(this, "笔记已移除，以下暂存文件未能清理：\n" + string.Join("\n", result.Remaining));
        }
        catch (Exception ex) { FlowDialog.Show(this, ex.Message, "删除失败"); }
        finally
        {
            deletingNote = false;
            libraryBusy = false;
            IsEnabled = true;
            if (MenuPage.Visibility != Visibility.Visible) Current.Editor?.Focus();
        }
    }
    private sealed record MenuRow(Page Target, string State, string Tint, string Detail)
    {
        public string Name => Target.Name;
        public string FolderLabel => Target.Data.Category;
    }

    /// <summary>菜单与编辑器共用窗口，切换页面不关闭标签或重新创建编辑器。</summary>
    private void ToggleMenu(object sender, RoutedEventArgs e) =>
        SetMenu(MenuPage.Visibility != Visibility.Visible && ExtensionPage.Visibility != Visibility.Visible);

    /// <summary>进入菜单时刷新分类统计，返回时恢复正在编辑的笔记和光标。</summary>
    private void SetMenu(bool visible)
    {
        ExtensionPage.Visibility = Visibility.Collapsed;
        MenuPage.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        EditorPage.Visibility = ExportAction.Visibility = HistoryAction.Visibility =
            visible ? Visibility.Collapsed : Visibility.Visible;
        MenuLabel.Text = visible ? "返回" : "菜单";
        MenuGlyph.Text = visible ? "\uE72B" : "\uE700";
        if (!visible)
        {
            MenuNotes.ItemsSource = null;
            Current.Editor?.Focus();
            return;
        }
        MenuSearch.Clear();
        ReloadCategories(0);
        MenuSearch.Focus();
    }

    /// <summary>只读取一级目录及索引计数，回收站中的笔记不参与分类统计。</summary>
    private void ReloadCategories(int index, string? selected = null)
    {
        var categories = new List<Category>
        {
            new("全部笔记", "\uE8F1", OpenNotes.Count() + closed.Count),
            new("已打开", "\uE8A5", OpenNotes.Count()),
            new("最近关闭", "\uE823", closed.Count),
            new("回收站", "\uE74D", trash.Count)
        };
        var counts = OpenNotes.Concat(closed).ToLookup(p => p.Data.Category, StringComparer.OrdinalIgnoreCase);
        categories.Add(new("未分类", "\uE8B7", counts[""].Count(), ""));
        try
        {
            foreach (string folder in store.Categories())
                categories.Add(new(folder, "\uE8B7", counts[folder].Count(), folder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FlowDialog.Show(this, "无法读取分类文件夹。\n" + ex.Message);
        }
        Categories.ItemsSource = categories;
        Categories.SelectedItem = categories.FirstOrDefault(c => selected != null && c.Folder == selected)
            ?? categories.ElementAtOrDefault(index) ?? categories[0];
        if (selected != null) Categories.ScrollIntoView(Categories.SelectedItem);
    }

    /// <summary>用户确认名称后创建真实目录，取消或名称冲突时不修改笔记。</summary>
    private void NewCategory(object sender, RoutedEventArgs e)
    {
        var dialog = new FlowDialog(this, "分类名称将用作笔记库中的文件夹名称。", "新建分类", true);
        dialog.InputPanel.Visibility = Visibility.Visible;
        dialog.ConfirmAction.Content = "创建";
        dialog.CancelAction.IsDefault = false;
        dialog.ConfirmAction.IsDefault = true;
        dialog.Loaded += (_, _) => dialog.FolderName.Focus();
        if (dialog.ShowDialog() != true) return;
        var name = dialog.FolderName.Text.Trim();
        try
        {
            if (Categories.Items.Cast<Category>().Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("此分类名称已存在。");
            store.CreateCategory(name);
            MenuSearch.Clear();
            ReloadCategories(0, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            FlowDialog.Show(this, ex.Message, "无法新建分类");
        }
    }

    /// <summary>按下时记录起点，回收站内的笔记需要先恢复。</summary>
    private void BeginNoteDrag(object sender, MouseButtonEventArgs e)
    {
        dragButton = Categories.SelectedIndex == 3 ? null : (Button)sender;
        dragStart = e.GetPosition(this);
    }

    /// <summary>超过系统拖动阈值后释放按钮捕获，避免放下时触发打开操作。</summary>
    private void DragNote(object sender, MouseEventArgs e)
    {
        if (sender != dragButton || e.LeftButton != MouseButtonState.Pressed || libraryBusy || writing || opening > 0) return;
        var delta = e.GetPosition(this) - dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var button = (Button)sender;
        dragButton = null;
        dragging = (MenuRow)button.DataContext;
        button.ReleaseMouseCapture();
        try { DragDrop.DoDragDrop(button, new DataObject("FlowNote.Entry", dragging.Target.Data.Id.ToString()), DragDropEffects.Move); }
        finally { dragging = null; }
    }

    /// <summary>只接受本窗口拖动到其他分类，拒绝外部文件或相同目录。</summary>
    private void FolderOver(object sender, DragEventArgs e)
    {
        var border = (Border)sender;
        var folder = ((Category)border.DataContext).Folder;
        var valid = dragging != null && folder != null && dragging.Target.Data.Category != folder;
        border.Tag = valid ? "over" : null;
        e.Effects = valid ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>离开分类行后移除拖放反馈。</summary>
    private void FolderLeave(object sender, DragEventArgs e) => ((Border)sender).Tag = null;

    /// <summary>先等待自动保存队列，再独占移动并刷新计数，不切换当前笔记。</summary>
    private async void FolderDrop(object sender, DragEventArgs e)
    {
        var border = (Border)sender;
        border.Tag = null;
        e.Handled = true;
        if (dragging == null || border.DataContext is not Category { Folder: string folder } ||
            folder == dragging.Target.Data.Category || libraryBusy) return;
        var page = dragging.Target;
        var selected = (Category)Categories.SelectedItem;
        e.Effects = DragDropEffects.Move;
        libraryBusy = true;
        IsEnabled = false;
        try
        {
            await Save();
            if (dirty) throw new IOException("请先保存待提交的笔记。");
            page.Data = await Task.Run(() => store.MoveNote(page.Data.Id, folder));
            ReloadCategories(Categories.SelectedIndex, selected.Folder);
            MenuFooter.Text = $"已将「{page.Name}」移到「{(folder == "" ? "未分类" : folder)}」";
        }
        catch (Exception ex) { FlowDialog.Show(this, ex.Message, "移动笔记失败"); }
        finally { libraryBusy = false; IsEnabled = true; }
    }

    /// <summary>切换分类时保留搜索词，回收站独立展示，避免误打开已删除记录。</summary>
    private void ChangeCategory(object sender, SelectionChangedEventArgs e) => FilterMenu(sender, e);

    /// <summary>仅筛选内存中的索引，不触发读取笔记正文或外部文件。</summary>
    private void FilterMenu(object sender, RoutedEventArgs e)
    {
        if (Categories.SelectedItem is not Category category) return;
        LibraryTitle.Text = category.Name;
        var query = MenuSearch.Text.Trim();
        SearchHint.Visibility = MenuSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var rows = new List<MenuRow>();
        if (category.IsFolder || Categories.SelectedIndex is 0 or 1)
            foreach (var page in OpenNotes)
                rows.Add(new(page, page == Current ? "●  当前笔记" : "已打开",
                    page == Current ? "#12745B" : "#747975", page.Data.Source?.Path ?? page.Name));
        if (category.IsFolder || Categories.SelectedIndex is 0 or 2)
            foreach (var page in closed)
                rows.Add(new(page, "最近关闭", "#747975", page.Data.Source?.Path ?? page.Name));
        if (Categories.SelectedIndex == 3)
            foreach (var page in trash)
                rows.Add(new(page, "恢复并打开", "#12745B", page.Data.Source?.Path ?? page.Name));
        var results = rows.Where(r => (!category.IsFolder || r.Target.Data.Category.Equals(category.Folder, StringComparison.OrdinalIgnoreCase))
            && r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        MenuNotes.ItemsSource = results;
        if (results.Length > 0 && MenuNotes.IsVisible) MenuNotes.ScrollIntoView(results[0]);
        EmptyMenu.Text = results.Length > 0 ? "" : query.Length > 0 ? "没有匹配的笔记" :
            category.IsFolder ? "从「全部笔记」拖入笔记，或在这里新建" : "这里还没有笔记";
        MenuFooter.Text = $"共 {results.Length} 篇    ·    " + (Categories.SelectedIndex == 3 ? "点击恢复笔记" : "拖到左侧分类即可移动    ·    Esc 返回编辑器");
    }

    /// <summary>单击列表行时按原笔记身份打开，允许不同笔记使用相同标题。</summary>
    private void OpenFromMenu(object sender, RoutedEventArgs e) =>
        NavigateTo((MenuRow)((Button)sender).DataContext);

    /// <summary>已打开的笔记直接切换，关闭记录复用恢复逻辑，回收站恢复前明确确认。</summary>
    private void NavigateTo(MenuRow row)
    {
        var page = row.Target;
        if (trash.Contains(page) && !FlowDialog.Ask(this, $"恢复并打开“{page.Name}”？", "恢复笔记")) return;
        SetMenu(false);
        if (Tabs.Items.Contains(page)) Tabs.SelectedItem = page;
        else Restore(page);
    }
}
