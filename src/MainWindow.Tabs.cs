using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FlowNote;

public partial class MainWindow
{
    private ListBoxItem? pressedTab;
    private ListBoxItem? insertionTab;
    private Point pressPoint;
    private int insertionIndex;
    private int PinnedCount => Tabs.Items.Cast<Page>().Count(p => p.Pinned);

    /// <summary>固定时追加到左侧固定区，取消时移到普通区最前，保留当前编辑页。</summary>
    private void ToggleTabPin(object sender, RoutedEventArgs e)
    {
        if (ItemsControl.ItemsControlFromItemContainer((MenuItem)sender) is not ContextMenu
            { PlacementTarget: FrameworkElement { DataContext: Page page } } || page.IsExtension || !Tabs.Items.Contains(page)) return;
        int boundary = PinnedCount;
        page.TogglePin();
        MoveTab(Tabs.Items.IndexOf(page), boundary);
        Tabs.ScrollIntoView(page);
        Changed();
    }

    /// <summary>拖动提示和最终落点采用同一分组边界，跨区拖动不会改变固定状态。</summary>
    private int ClampGap(Page page, int gap) =>
        page.Pinned ? Math.Min(gap, PinnedCount) : Math.Max(gap, PinnedCount);

    /// <summary>仅接管标签主体的左键，关闭按钮和横向滚动条仍按原行为响应。</summary>
    private void StartTabGesture(object sender, MouseButtonEventArgs e)
    {
        var hit = e.OriginalSource as DependencyObject;
        while (hit is Visual && hit is not ListBoxItem)
        {
            if (hit is Button || hit == Tabs) return;
            hit = VisualTreeHelper.GetParent(hit);
        }
        if (hit is not ListBoxItem item || item.DataContext is not Page) return;
        if (!Tabs.CaptureMouse()) return;
        pressedTab = item;
        pressPoint = e.GetPosition(Tabs);
        e.Handled = true;
    }

    /// <summary>超过系统拖动距离后按标签中点确定插入位置，靠近边缘时滚动长标签栏。</summary>
    private void TrackTabGesture(object sender, MouseEventArgs e)
    {
        if (pressedTab == null || e.LeftButton != MouseButtonState.Pressed) return;
        var point = e.GetPosition(Tabs);
        if (insertionTab == null && Math.Abs(point.X - pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance) return;
        DependencyObject? ancestor = pressedTab;
        while (ancestor != null && ancestor is not ScrollViewer && ancestor != Tabs)
            ancestor = VisualTreeHelper.GetParent(ancestor);
        if (ancestor is ScrollViewer viewer)
        {
            if (point.X < 18) viewer.LineLeft();
            else if (point.X > Tabs.ActualWidth - 18) viewer.LineRight();
        }
        for (int i = 0; i < Tabs.Items.Count; i++)
        {
            if (Tabs.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem tab) continue;
            var x = e.GetPosition(tab).X;
            if (x > tab.ActualWidth && i < Tabs.Items.Count - 1) continue;
            if (insertionTab != null) insertionTab.Tag = null;
            bool after = x >= tab.ActualWidth / 2;
            insertionIndex = ClampGap((Page)pressedTab.DataContext, after ? i + 1 : i);
            int marker = Math.Min(insertionIndex, Tabs.Items.Count - 1);
            insertionTab = (ListBoxItem)Tabs.ItemContainerGenerator.ContainerFromIndex(marker);
            insertionTab.Tag = insertionIndex == marker ? "before" : "after";
            Tabs.Cursor = Cursors.SizeWE;
            break;
        }
        e.Handled = true;
    }

    /// <summary>轻点正常切页，拖动只调整顺序；拖出标签区松开则取消。</summary>
    private void FinishTabGesture(object sender, MouseButtonEventArgs e)
    {
        if (pressedTab?.DataContext is not Page page) return;
        bool moving = insertionTab != null;
        var point = e.GetPosition(Tabs);
        ResetTabGesture();
        e.Handled = true;
        if (!new Rect(Tabs.RenderSize).Contains(point)) return;
        if (moving) MoveTab(Tabs.Items.IndexOf(page), insertionIndex);
        else Tabs.SelectedItem = page;
    }

    /// <summary>切换窗口导致鼠标捕获丢失时取消本次拖动。</summary>
    private void CancelTabGesture(object sender, MouseEventArgs e)
    {
        if (pressedTab != null && !Tabs.IsMouseCaptured) ResetTabGesture();
    }

    /// <summary>结束手势时清除插入线并恢复正常鼠标操作。</summary>
    private void ResetTabGesture()
    {
        pressedTab = null;
        if (insertionTab != null) insertionTab.Tag = null;
        insertionTab = null;
        Tabs.Cursor = null;
        if (Tabs.IsMouseCaptured) Tabs.ReleaseMouseCapture();
    }

    /// <summary>插入位置以移动前的标签间隙计数，保留当前页和原编辑器，复用会话保存队列。</summary>
    public void MoveTab(int source, int gap)
    {
        if (source < 0 || source >= Tabs.Items.Count || gap < 0 || gap > Tabs.Items.Count) return;
        gap = ClampGap((Page)Tabs.Items[source], gap);
        int destination = gap > source ? gap - 1 : gap;
        if (destination == source) return;
        var active = Current;
        var page = Tabs.Items[source];
        Tabs.Items.RemoveAt(source);
        Tabs.Items.Insert(destination, page);
        Tabs.SelectedItem = active;
        Tabs.ScrollIntoView(page);
        Changed();
    }

    /// <summary>保留右键命中的标签，即使它原先未激活也不误关。</summary>
    private void CloseOtherTabs(object sender, RoutedEventArgs e)
    {
        if (ItemsControl.ItemsControlFromItemContainer((MenuItem)sender) is ContextMenu
            { PlacementTarget: FrameworkElement { DataContext: Page page } } && Tabs.Items.Contains(page))
            CloseGroup(page);
    }

    /// <summary>批量关闭跳过固定页，仅在无保留页时补空白页。</summary>
    private void CloseAllTabs(object sender, RoutedEventArgs e) => CloseGroup(null);

    /// <summary>先保留目标页，再移除其余标签，避免加载每个未读标签或丢失待保存内容。</summary>
    private void CloseGroup(Page? keep)
    {
        var removed = Tabs.Items.Cast<Page>().Where(p => p != keep && !p.Pinned).ToList();
        if (removed.Count == 0) return;
        keep ??= Current.Pinned ? Current : Tabs.Items.Cast<Page>().FirstOrDefault(p => p.Pinned);
        if (keep != null) Tabs.SelectedItem = keep;
        closed.InsertRange(0, removed.Where(page => !page.IsExtension));
        foreach (var page in removed)
            if (page.ExtensionContent is FeedView feed) _ = feed.StopAsync();
        if (keep == null)
        {
            Tabs.Items.Clear();
            Create(this, new RoutedEventArgs());
        }
        else
        {
            foreach (var page in removed) Tabs.Items.Remove(page);
            if (!OpenNotes.Any()) Create(this, new RoutedEventArgs());
            else Changed();
        }
    }
}
