using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using LinkBridge.Core;
namespace LinkBridge.Windows;
public partial class MainWindow : Window
{
    private LinkService? service;
    private readonly CancellationTokenSource stopping = new();
    private bool closed;
    public MainWindow() => InitializeComponent();
    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        try
        {
            service = new LinkService(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkBridge"));
            service.Store.Changed += () => Dispatcher.InvokeAsync(RefreshHistory);
            await service.StartAsync(stopping.Token);
            StatusText.Text = $"安全服务已启动 · TCP {service.Port}";
            RefreshAddresses(sender, args); RefreshHistory();
        }
        catch (Exception e) { StatusText.Text = "启动失败：" + e.Message; }
    }
    private void RefreshHistory()
    {
        if (service is null) return;
        History.ItemsSource = service.Store.List().Select(x => new Row(x)).ToArray();
    }
    private void RefreshAddresses(object sender, RoutedEventArgs args)
    {
        var old = Addresses.Text;
        var list = LinkService.LocalAddresses();
        Addresses.ItemsSource = list;
        if (!string.IsNullOrWhiteSpace(old)) Addresses.Text = old; else if (list.Length > 0) Addresses.SelectedIndex = 0;
    }
    private void CopyPairing(object sender, RoutedEventArgs args)
    {
        if (service is null || !System.Net.IPAddress.TryParse(Addresses.Text, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) { MessageBox.Show("请选择或输入电脑的 IPv4 地址。"); return; }
        Clipboard.SetText(service.Pairing(address.ToString())); StatusText.Text = "配对链接已复制，请通过可信方式交给手机";
    }
    private void SendText(object sender, RoutedEventArgs args)
    {
        try { if (service is null) return; service.Store.AddText(MessageInput.Text, "pc"); MessageInput.Clear(); }
        catch (Exception e) { MessageBox.Show(e.Message); }
    }
    private async void SendFile(object sender, RoutedEventArgs args)
    {
        if (service is null) return;
        var dialog = new OpenFileDialog(); if (dialog.ShowDialog() != true) return;
        try { await using var source = File.OpenRead(dialog.FileName); StatusText.Text="正在准备文件…"; await service.Store.AddFileAsync(Path.GetFileName(dialog.FileName), source, "pc", source.Length, null, stopping.Token); StatusText.Text="文件已准备，手机刷新后可下载"; }
        catch (Exception e) { StatusText.Text="发送失败：" + e.Message; }
    }
    private void SaveFile(object sender, RoutedEventArgs args)
    {
        if (service is null || History.SelectedItem is not Row row || row.Item.Kind != "file") return;
        var dialog = new SaveFileDialog { FileName = row.Item.Name }; if (dialog.ShowDialog() != true) return;
        try { File.Copy(service.Store.FilePath(row.Item), dialog.FileName, true); StatusText.Text="已保存文件"; } catch(Exception e) { MessageBox.Show(e.Message); }
    }
    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (closed) return; args.Cancel = true; stopping.Cancel(); try { if (service is not null) await service.DisposeAsync(); } finally { closed = true; Close(); }
    }
    public sealed record Row(TransferItem Item) { public string Time => Item.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"); public string Direction=>Item.Direction=="pc"?"电脑":"手机"; public string Kind=>Item.Kind=="file"?"文件":"文字"; public string Content=>Item.Kind=="file"?Item.Name:Item.Text; public string Size=>Item.Kind=="file"?$"{Item.Size:N0} B":""; }
}
