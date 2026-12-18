using System.Windows;
using System.Windows.Controls;

namespace FlowNote;

public partial class FlowDialog : Window
{
    /// <summary>统一应用内确认和错误提示，文件及目录选择继续使用系统对话框。</summary>
    public FlowDialog(Window owner, string message, string title, bool confirm)
    {
        Owner = owner;
        Resources[typeof(Button)] = owner.FindResource(typeof(Button));
        InitializeComponent();
        Title = Heading.Text = title;
        Body.Text = message;
        CancelAction.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        ConfirmAction.Content = confirm ? title switch
        {
            "更改存储位置" => "确认迁移",
            "导入独立笔记" => "确认导入",
            "移到回收站" => "移到回收站",
            "永久删除笔记" => "永久删除",
            _ => "继续"
        } : "知道了";
        CancelAction.IsDefault = confirm;
        ConfirmAction.IsDefault = !confirm;
        Loaded += (_, _) => (confirm ? CancelAction : ConfirmAction).Focus();
    }

    /// <summary>只有主动确认才提交，关闭或取消始终不执行删除、导入或迁移。</summary>
    private void Confirm(object sender, RoutedEventArgs e) => DialogResult = true;

    /// <summary>显示单按钮信息，关闭只返回原页面。</summary>
    public static void Show(Window owner, string message, string title = "FlowNote") =>
        new FlowDialog(owner, message, title, false).ShowDialog();

    /// <summary>对影响磁盘的操作默认聚焦取消，保留原有显式确认边界。</summary>
    public static bool Ask(Window owner, string message, string title) =>
        new FlowDialog(owner, message, title, true).ShowDialog() == true;
}
