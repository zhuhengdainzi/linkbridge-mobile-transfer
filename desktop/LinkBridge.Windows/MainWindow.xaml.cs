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
    private bool closed, ready, checkingUpdate;
    public MainWindow() => InitializeComponent();
    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        try
        {
            service = new LinkService(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkBridge"));
            service.Store.Changed += () => Dispatcher.InvokeAsync(RefreshHistory);
            await service.StartAsync(stopping.Token);
            ready = true; StatusText.Text = $"连接服务正常 · HTTPS {service.Port}";
            RefreshAddresses(sender, args); RefreshHistory();
        }
        catch (Exception e) { StatusText.Text = "启动失败：" + e.Message; }
        await CheckUpdateAsync(false);
    }
    private async void CheckUpdate(object sender, RoutedEventArgs args) => await CheckUpdateAsync(true);
    private async Task CheckUpdateAsync(bool manual)
    {
        if (checkingUpdate || closed) return;
        checkingUpdate = true;
        UpdateButton.IsEnabled = false;
        try
        {
            var update = await UpdateService.CheckAsync(stopping.Token);
            if (closed || stopping.IsCancellationRequested) return;
            if (update is null)
            {
                if (manual) MessageBox.Show(this, "当前已是最新版本 " + UpdateService.CurrentVersion, "检查更新");
                return;
            }
            UpdateButton.Content = "新版 " + update.Version;
            var result = MessageBox.Show(this,
                $"当前版本 {UpdateService.CurrentVersion}\n发现新版本 {update.Version}（{update.Size / 1048576.0:F1} MB）。\n是否打开官方下载？下载后关闭旧程序并运行新版 EXE，原数据会保留。",
                "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result == MessageBoxResult.Yes)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(update.Download.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception e) { if (manual && !closed) MessageBox.Show(this, "检查更新失败，请稍后重试：" + e.Message, "检查更新"); }
        finally { checkingUpdate = false; if (!closed) UpdateButton.IsEnabled = true; }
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
        var mesh = list.Where(LinkService.IsMesh).ToArray();
        MeshHint.Text = mesh.Length == 0
            ? "未发现组网地址：请先连接 Tailscale，再刷新网络，手机扫码。"
            : "已发现组网地址：" + string.Join("、", mesh) + "。请确认手机 Tailscale 同样在线。";
        if (list.Contains(old)) Addresses.SelectedItem = old; else if (list.Length > 0) Addresses.SelectedIndex = 0;
        UpdateQr();
    }
    private void AddressChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs args) =>
        Dispatcher.InvokeAsync(UpdateQr);
    private void UpdateQr()
    {
        if (!ready || service is null || Addresses.SelectedItem is not string address)
        { PairingQr.Source = null; PairingHint.Text = "等待可用的网络地址"; return; }
        PairingQr.Source = PairingQrService.Render(service.Pairing(address));
        PairingHint.Text = $"在手机 App 中扫码 · {address}:{service.Port}";
    }
    private void CopyPairing(object sender, RoutedEventArgs args)
    {
        if (!ready || service is null || !System.Net.IPAddress.TryParse(Addresses.Text, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) { MessageBox.Show("请选择或输入电脑的 IPv4 地址。"); return; }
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
    private void CopyText(object sender, RoutedEventArgs args)
    {
        if (History.SelectedItem is not Row row || row.Item.Kind == "file")
        { StatusText.Text = "请选择一条文字记录"; return; }
        try { Clipboard.SetText(row.Item.Text); StatusText.Text = "文字已复制"; }
        catch (Exception e) { StatusText.Text = "复制失败：" + e.Message; }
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
