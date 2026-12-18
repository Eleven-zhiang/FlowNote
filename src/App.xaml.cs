using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;

namespace FlowNote;

public partial class App : Application
{
    private readonly Mutex gate = new(false, @"Local\FlowNote.Desktop");
    private readonly EventWaitHandle wake = new(false, EventResetMode.AutoReset, @"Local\FlowNote.Show");
    private RegisteredWaitHandle? listener;
    private Forms.NotifyIcon? tray;
    private bool exiting;

    /// <summary>启动时独占当前会话，避免两个窗口互相覆盖草稿；读取异常时保留原文件。</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            try
            {
                if (!gate.WaitOne(0))
                {
                    wake.Set();
                    Shutdown();
                    return;
                }
            }
            catch (AbandonedMutexException) { /* 上次异常退出后，当前线程已取得锁。 */ }
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowNote");
            var window = new MainWindow(DraftStore.Configured(folder));
            MainWindow = window;
            window.Show();
            // 在窗口自身的保存检查之后处理关闭，不能隐藏保存失败的提示。
            window.Closing += (_, args) =>
            {
                if (args.Cancel || exiting) return;
                args.Cancel = true;
                tray ??= CreateTray();
                tray.Visible = true;
                window.Hide();
            };
            listener = ThreadPool.RegisterWaitForSingleObject(wake,
                (_, _) => Dispatcher.InvokeAsync(RestoreWindow), null, Timeout.Infinite, false);
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法启动 FlowNote，未覆盖原草稿。\n" + ex.Message);
            Shutdown(1);
        }
    }

    /// <summary>第一次收起时加载应用图标，左键恢复窗口，右键提供正常退出入口。</summary>
    private Forms.NotifyIcon CreateTray()
    {
        using var stream = GetResourceStream(new Uri("FlowNote.ico", UriKind.Relative)).Stream;
        using var source = new System.Drawing.Icon(stream, 32, 32);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 FlowNote", null, (_, _) => RestoreWindow());
        menu.Items.Add("退出", null, (_, _) => ExitFromTray());
        var icon = new Forms.NotifyIcon
        {
            Icon = (System.Drawing.Icon)source.Clone(), Text = "FlowNote", ContextMenuStrip = menu
        };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) RestoreWindow();
        };
        return icon;
    }

    /// <summary>托盘点击或再次启动时唤回原会话，保留已最大化的窗口状态。</summary>
    private void RestoreWindow()
    {
        if (exiting || MainWindow is not { } window) return;
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
        window.Activate();
        if (tray != null) tray.Visible = false;
    }

    /// <summary>仅托盘明确退出时放行关闭，若保存阻止退出则让用户继续处理。</summary>
    private void ExitFromTray()
    {
        RestoreWindow();
        exiting = true;
        try { MainWindow.Close(); }
        finally { exiting = false; }
    }

    /// <summary>系统注销或关机时不转入托盘，交由 WPF 执行关闭流程。</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        exiting = !e.Cancel;
    }

    /// <summary>应用真正退出时停止唤醒监听并移除托盘图标。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        wake.Dispose();
        if (tray != null)
        {
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Icon?.Dispose();
            tray.Dispose();
        }
        gate.Dispose();
        base.OnExit(e);
    }
}
