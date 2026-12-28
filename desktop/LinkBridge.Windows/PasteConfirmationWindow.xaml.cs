using System.Windows;

namespace LinkBridge.Windows;

internal partial class PasteConfirmationWindow : Window
{
    public PasteConfirmationWindow(Window owner, string target, ClipboardAttachmentService batch)
    {
        InitializeComponent();
        Owner = owner;
        TargetLabel.Text = "发送给：" + target;
        Entries.ItemsSource = batch.Entries;
        Summary.Text = $"共 {batch.Entries.Count} 个附件" +
            (batch.Skipped == 0 ? "" : $"；已忽略 {batch.Skipped} 个不可用、过大或文件夹项目");
    }
    private void Cancel(object sender, RoutedEventArgs args) => DialogResult = false;
    private void Confirm(object sender, RoutedEventArgs args) => DialogResult = true;
}
