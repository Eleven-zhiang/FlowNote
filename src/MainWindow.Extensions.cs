
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FlowNote;

public partial class MainWindow
{
    private ExtensionSettings extensionSettings = new([]);
    private ExtensionDefinition[] installedExtensions = [];
    private Task? extensionLoad;
    private bool managingExtension;

    /// <summary>窗口加载后异步读取启用状态。全关闭时无需访问安装目录。</summary>
    internal Task LoadExtensions() => extensionLoad ??= InitializeExtensions();

    /// <summary>启动只发现已启用的扩展，不创建标签或运行扩展进程。</summary>
    private async Task InitializeExtensions()
    {
        extensionSettings = await Task.Run(extensions.ReadSettings);
        if (extensionSettings.Enabled.Length > 0)
            await DiscoverExtensions();
    }

    /// <summary>刷新发现结果和下拉入口，无法读取扩展目录时笔记继续可用。</summary>
    private async Task DiscoverExtensions()
    {
        try { installedExtensions = await Task.Run(extensions.Discover); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            installedExtensions = [];
            ExtensionFooter.Text = "无法读取扩展目录。";
        }
        NewNoteMenuButton.Visibility = installedExtensions.Any(IsExtensionEnabled)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>仅用户显式启用的扩展可以打开。</summary>
    private bool IsExtensionEnabled(ExtensionDefinition extension) =>
        extensionSettings.Enabled.Contains(extension.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>管理页隐藏编辑区域，返回时保留原标签和光标。</summary>
    private async void ShowExtensions(object sender, RoutedEventArgs e)
    {
        MenuPage.Visibility = EditorPage.Visibility = ExportAction.Visibility = HistoryAction.Visibility = Visibility.Collapsed;
        ExtensionPage.Visibility = Visibility.Visible;
        MenuLabel.Text = "返回";
        MenuGlyph.Text = "\uE72B";
        await RunExtensionAction(DiscoverExtensions);
    }

    /// <summary>用现有主题排列扩展和暂停开关，各操作完成后重新生成状态。</summary>
    private void RenderExtensions()
    {
        ExtensionCards.Children.Clear();
        if (installedExtensions.Length == 0)
            ExtensionCards.Children.Add(new TextBlock { Text = "暂无已安装扩展", Margin = new Thickness(0, 8, 0, 16) });

        foreach (var extension in installedExtensions)
        {
            bool enabled = IsExtensionEnabled(extension);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var toggle = new Button { Content = enabled ? "停用" : "启用", Padding = new Thickness(9, 6, 9, 6) };
            toggle.Click += async (_, _) => await RunExtensionAction(async () =>
            {
                await SetExtensionEnabled(extension, !enabled);
                if (enabled) await CloseExtensionAsync(extension.Id);
            });
            var settings = new Button { Content = "设置", IsEnabled = enabled, Padding = new Thickness(9, 6, 9, 6) };
            settings.Click += (_, _) => OpenExtension(extension, configure: true);
            var more = new Button { Content = "⋯", ToolTip = "更新或卸载", Padding = new Thickness(9, 6, 9, 6) };
            more.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = more, Placement = PlacementMode.Bottom };
                var update = new MenuItem { Header = "从文件夹更新…" };
                update.Click += (_, _) => SelectExtensionPackage(extension);
                var remove = new MenuItem { Header = "卸载…" };
                remove.Click += async (_, _) =>
                {
                    if (!FlowDialog.Ask(this, $"卸载「{extension.Manifest.Name}」？自选与设置将保留。", "卸载扩展")) return;
                    await RunExtensionAction(async () =>
                    {
                        await CloseExtensionAsync(extension.Id);
                        await SetExtensionEnabled(extension, false);
                        try { await Task.Run(() => extensions.Uninstall(extension)); }
                        finally { await DiscoverExtensions(); }
                    });
                };
                menu.Items.Add(update);
                menu.Items.Add(remove);
                menu.IsOpen = true;
            };
            actions.Children.Add(toggle);
            actions.Children.Add(settings);
            actions.Children.Add(more);

            var labels = new StackPanel();
            labels.Children.Add(new TextBlock { Text = extension.Manifest.Name, FontSize = 15, FontWeight = FontWeights.SemiBold });
            labels.Children.Add(new TextBlock
            {
                Text = $"v{extension.Manifest.Version}   ·   {(enabled ? "已启用" : "已停用")}   ·   {extension.Manifest.Description}",
                FontSize = 12, Foreground = Brushes.DimGray, Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap
            });
            var row = new DockPanel();
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            row.Children.Add(labels);
            ExtensionCards.Children.Add(new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(233, 234, 232)), BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 14, 0, 14), Child = row
            });
        }

        var background = new CheckBox { Content = "后台自动暂停", IsChecked = extensionSettings.PauseInBackground, Margin = new Thickness(0, 18, 0, 10) };
        background.Click += async (_, _) => await RunExtensionAction(() =>
            SaveExtensionSettings(extensionSettings with { PauseInBackground = background.IsChecked == true }));
        var tray = new CheckBox { Content = "最小化或进入托盘时自动暂停", IsChecked = extensionSettings.PauseInTray, Margin = new Thickness(0, 0, 0, 10) };
        tray.Click += async (_, _) => await RunExtensionAction(() =>
            SaveExtensionSettings(extensionSettings with { PauseInTray = tray.IsChecked == true }));
        ExtensionCards.Children.Add(background);
        ExtensionCards.Children.Add(tray);
        ExtensionCards.Children.Add(new TextBlock { Text = "关闭标签时释放资源", Foreground = Brushes.DimGray });
    }

    /// <summary>管理操作串行执行，磁盘操作在后台完成，失败后恢复控件和有效状态。</summary>
    private async Task RunExtensionAction(Func<Task> action)
    {
        if (managingExtension) return;
        managingExtension = true;
        ExtensionPage.IsEnabled = false;
        ExtensionFooter.Text = "";
        try { await LoadExtensions(); await action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            ExtensionFooter.Text = ex.Message;
        }
        finally
        {
            managingExtension = false;
            ExtensionPage.IsEnabled = true;
            RenderExtensions();
        }
    }

    /// <summary>只在状态落盘成功后更新菜单和运行行为。</summary>
    private async Task SaveExtensionSettings(ExtensionSettings settings)
    {
        await Task.Run(() => extensions.SaveSettings(settings));
        extensionSettings = settings;
        NewNoteMenuButton.Visibility = installedExtensions.Any(IsExtensionEnabled)
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshExtensionActivity();
    }

    /// <summary>更新指定包的启用状态，其他扩展和暂停设置保持原样。</summary>
    private Task SetExtensionEnabled(ExtensionDefinition extension, bool enabled)
    {
        var ids = extensionSettings.Enabled.Where(id => !id.Equals(extension.Id, StringComparison.OrdinalIgnoreCase));
        return SaveExtensionSettings(extensionSettings with { Enabled = enabled ? [.. ids, extension.Id] : [.. ids] });
    }

    /// <summary>将同一扩展聚焦到现有标签，按需创建兼容清单协议的视图。</summary>
    internal void OpenExtension(ExtensionDefinition extension, bool configure = false)
    {
        if (!IsExtensionEnabled(extension) || !installedExtensions.Any(item => item.Id == extension.Id)) return;
        var page = Tabs.Items.Cast<Page>().FirstOrDefault(item => item.ExtensionId == extension.Id);
        if (page == null)
        {
            page = new Page(extension, new FeedView(extension, extensions.OptionsFile(extension.Id)));
            Tabs.Items.Add(page);
        }
        SetMenu(false);
        Tabs.SelectedItem = page;
        if (configure && page.ExtensionContent is FeedView feed) feed.FocusOptions();
    }

    /// <summary>仅在存在已启用的扩展时显示下拉，普通新建按钮和 Ctrl+N 仍直接新建笔记。</summary>
    private void OpenNewMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom, MinWidth = 168 };
        var create = new MenuItem { Header = "新建笔记", InputGestureText = "Ctrl+N" };
        create.Click += Create;
        menu.Items.Add(create);
        menu.Items.Add(new Separator());
        foreach (var definition in installedExtensions.Where(IsExtensionEnabled))
        {
            var item = new MenuItem { Header = definition.Manifest.Name.Replace("_", "__") };
            item.Click += (_, _) => OpenExtension(definition);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = "管理扩展" };
        manage.Click += ShowExtensions;
        menu.Items.Add(manage);
        menu.IsOpen = true;
    }

    /// <summary>从本地文件夹安装预编译包，默认停用。</summary>
    private void InstallExtension(object sender, RoutedEventArgs e) => SelectExtensionPackage(null);

    /// <summary>更新须匹配原扩展 ID，停止并等待工作进程后再替换安装目录。</summary>
    private async void SelectExtensionPackage(ExtensionDefinition? previous)
    {
        var picker = new OpenFolderDialog { Title = "选择包含 extension.json 的扩展文件夹" };
        if (picker.ShowDialog(this) != true) return;
        await RunExtensionAction(async () =>
        {
            var package = await Task.Run(() => ExtensionManager.ReadPackage(picker.FolderName));
            if (previous != null && previous.Id != package.Id) throw new IOException("所选包与要更新的扩展不匹配。");
            var action = previous == null ? "安装" : "更新";
            if (!FlowDialog.Ask(this, $"{action}「{package.Manifest.Name}」v{package.Manifest.Version}？\n扩展打开时会运行包中的程序，请确认来源可信。", "确认" + action))
                return;
            if (previous != null) await CloseExtensionAsync(previous.Id);
            else if (IsExtensionEnabled(package)) await SetExtensionEnabled(package, false);
            await Task.Run(() => extensions.Install(package, previous != null));
            await DiscoverExtensions();
        });
    }

    /// <summary>移除扩展标签并等待本次刷新彻底结束，避免替换仍被占用的程序。</summary>
    private async Task CloseExtensionAsync(string id)
    {
        var page = Tabs.Items.Cast<Page>().FirstOrDefault(item => item.ExtensionId == id);
        if (page?.ExtensionContent is not FeedView view) return;
        var stopped = view.StopAsync();
        RemovePage(page, closed);
        await stopped;
    }

    /// <summary>扩展之外的页面、后台标签和隐藏窗口按当前暂停偏好更新活动状态。</summary>
    private void RefreshExtensionActivity()
    {
        if (Tabs == null || installedExtensions.Length == 0) return;
        bool hidden = !IsVisible || WindowState == WindowState.Minimized;
        foreach (var page in Tabs.Items.Cast<Page>())
        {
            if (page.ExtensionContent is not FeedView view) continue;
            bool selected = page == Current && EditorPage.Visibility == Visibility.Visible;
            view.SetActivity((selected || !extensionSettings.PauseInBackground) && (!hidden || !extensionSettings.PauseInTray));
        }
    }

    /// <summary>真实退出时取消所有扩展进程的刷新请求。</summary>
    private void StopExtensionTabs()
    {
        foreach (var page in Tabs.Items.Cast<Page>())
            if (page.ExtensionContent is FeedView view) _ = view.StopAsync();
    }
}
