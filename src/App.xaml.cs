using System.IO;
using System.Windows;

namespace FlowNote;

public partial class App : Application
{
    private readonly Mutex gate = new(false, @"Local\FlowNote.Desktop");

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
                    MessageBox.Show("FlowNote 已在运行。");
                    Shutdown();
                    return;
                }
            }
            catch (AbandonedMutexException) { /* 上次异常退出后，当前线程已取得锁。 */ }
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowNote");
            new MainWindow(DraftStore.Configured(folder)).Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法启动 FlowNote，未覆盖原草稿。\n" + ex.Message);
            Shutdown(1);
        }
    }
}
