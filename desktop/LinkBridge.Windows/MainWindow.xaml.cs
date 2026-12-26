using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using LinkBridge.Core;
namespace LinkBridge.Windows;
public partial class MainWindow : Window
{
    private LinkService? service;
    private readonly CancellationTokenSource stopping = new();
    private bool closed, closing, ready, starting, checkingUpdate;
    private string? pendingUpdate;
    private string startupError = "";
    private readonly ObservableCollection<Row> rows = new();
    private readonly System.Windows.Threading.DispatcherTimer remoteStatus = new() { Interval = TimeSpan.FromSeconds(3) };
    public MainWindow()
    {
        InitializeComponent();
        History.ItemsSource = rows;
        remoteStatus.Tick += (_,_) => UpdateRemoteHint();
        remoteStatus.Start();
    }
    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        await StartServiceAsync();
        await CheckUpdateAsync(false);
    }
    private async void RetryService(object sender, RoutedEventArgs args) => await StartServiceAsync();
    private async Task StartServiceAsync()
    {
        if (starting || ready || closing) return;
        starting = true;
        RetryButton.IsEnabled = false;
        StatusText.Text = "正在启动 HTTPS 传输服务…";
        startupError = "";
        LinkService? candidate = null;
        try
        {
            candidate = new LinkService(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkBridge"));
            await candidate.StartAsync(stopping.Token);
            if (closing) { await candidate.DisposeAsync(); return; }
            service = candidate;
            if (Uri.TryCreate(RelayHostService.ProductionEndpoint, UriKind.Absolute, out var relayEndpoint))
            {
                try { if (service.RelayActivated) service.EnableRelay(relayEndpoint); } catch { /* LAN remains available. */ }
            }
            service.Store.Changed += () => Dispatcher.InvokeAsync(RefreshHistory);
            ready = true;
            RetryButton.Visibility = Visibility.Collapsed;
            StatusText.Text = $"连接服务正常 · HTTPS {service.Port}";

        }
        catch (Exception e)
        {
            if (candidate is not null) { try { await candidate.DisposeAsync(); } catch { } }
            service = null;
            ready = false;
            if (!closing)
            {
                startupError = "传输服务未启动：" + e.GetBaseException().Message;
                StatusText.Text = startupError + "。请确认旧版已退出，再点击重试服务。";
                PairingQr.Source = null;
                PairingHint.Text = "服务未启动，二维码暂不可用";
                RetryButton.Visibility = Visibility.Visible;
            }
        }
        finally { starting = false; if (!closing) RetryButton.IsEnabled = true; }
        // A QR or history rendering failure must not shut down a working listener.
        if (ready && !closing)
        {
            try { RefreshNetwork(); }
            catch (Exception e) { PairingHint.Text = "网络地址刷新失败，请重试"; StatusText.Text = e.GetBaseException().Message; }
            try { RefreshHistory(); }
            catch (Exception e) { StatusText.Text = "历史加载失败：" + e.GetBaseException().Message; }
        }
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
                $"当前版本 {UpdateService.CurrentVersion}\n发现新版本 {update.Version}（{update.Size / 1048576.0:F1} MB）。\n是否立即下载新版？下载完成后可自动关闭旧版并启动新版，原数据保留。",
                "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result == MessageBoxResult.Yes)
                await DownloadUpdateAsync(update);
        }
        catch (Exception e) { if (manual && !closed) MessageBox.Show(this, "检查更新失败，请稍后重试：" + e.Message, "检查更新"); }
        finally { checkingUpdate = false; if (!closed && !closing) { UpdateButton.IsEnabled = true; UpdateButton.Content = "检查更新"; } }
    }
    private async Task DownloadUpdateAsync(UpdateInfo update)
    {
        string path;
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkBridge", "Updates");
            var progress = new Progress<double>(value =>
            {
                if (!closing) UpdateButton.Content = $"下载中 {value:P0}";
            });
            path = await UpdateDownloadService.DownloadAsync(update, root, progress, stopping.Token);
        }
        catch (Exception e)
        {
            if (!closing) ShowDownloadFallback(update.Download, e.GetBaseException().Message);
            return;
        }
        if (closing) return;
        UpdateButton.Content = "下载完成";
        var answer = MessageBox.Show(this,
            $"新版已下载并通过 SHA-256 完整性校验。\n{path}\n\n是否关闭旧程序、立即运行新版？",
            "更新下载成功", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (answer == MessageBoxResult.Yes)
        {
            pendingUpdate = path;
            Close();
        }
        else
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
        }
    }
    private void ShowDownloadFallback(Uri address, string error)
    {
        var dialog = new Window
        {
            Title = "更新下载失败", Owner = this, Width = 560, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = System.Windows.Media.Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "下载失败，未保留不完整安装包。请复制地址到浏览器下载。\n" + error,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new TextBox { Text = address.AbsoluteUri, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true, Padding = new Thickness(8) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0) };
        var copy = new Button { Content = "复制地址", Padding = new Thickness(12, 7, 12, 7) };
        copy.Click += (_, _) => { try { Clipboard.SetText(address.AbsoluteUri); copy.Content = "已复制"; } catch { MessageBox.Show(dialog, "请鼠标选择地址后 Ctrl+C。"); } };
        var browser = new Button { Content = "浏览器下载", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(8, 0, 0, 0) };
        browser.Click += (_, _) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true }); } catch { MessageBox.Show(dialog, "请复制地址到浏览器。"); } };
        var close = new Button { Content = "关闭", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(8, 0, 0, 0) };
        close.Click += (_, _) => dialog.Close();
        buttons.Children.Add(copy); buttons.Children.Add(browser); buttons.Children.Add(close);
        panel.Children.Add(buttons); dialog.Content = panel; dialog.ShowDialog();
    }
    private void RefreshHistory()
    {
        if (service is null) return;
        // Preserve existing row controls so newly arriving messages do not
        // destroy text selection/focus. Display chronologically like a chat.
        var scroll = FindDescendant<ScrollViewer>(History);
        bool follow = rows.Count == 0 || scroll is null ||
            scroll.VerticalOffset >= scroll.ScrollableHeight - 1;
        var latest = service.Store.List().OrderBy(x => x.Time)
            .ThenBy(x => x.Id).ToArray();
        var ids = latest.Select(x => x.Id).ToHashSet();
        for (int i = rows.Count - 1; i >= 0; i--)
            if (!ids.Contains(rows[i].Item.Id)) rows.RemoveAt(i);
        var known = rows.Select(x => x.Item.Id).ToHashSet();
        for (int i = 0; i < latest.Length; i++)
            if (known.Add(latest[i].Id)) rows.Insert(i, new Row(latest[i]));
        if (follow && rows.Count > 0) History.ScrollIntoView(rows[^1]);
    }
    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is T nested) return nested;
        }
        return null;
    }
    private async void RefreshAddresses(object sender, RoutedEventArgs args)
    {
        if (!ready) { await StartServiceAsync(); return; }
        RefreshNetwork();
    }
    private void RefreshNetwork()
    {
        var old = Addresses.Text;
        var list = LinkService.LocalAddresses();
        Addresses.ItemsSource = list;
        UpdateRemoteHint();
        if (list.Contains(old)) Addresses.SelectedItem = old; else if (list.Length > 0) Addresses.SelectedIndex = 0;
        UpdateQr();
    }
    private void UpdateRemoteHint()
    {
        if (closing || service is null || !ready) return;
        if (service.RelayOnline && PairingQr.Source is null && Addresses.Items.Count == 0) UpdateQr();
        ActivateRemote.Visibility = service.RelayActivated && service.RelayOnline ? Visibility.Collapsed : Visibility.Visible;
        MeshHint.Text = service.RelayOnline ? "异地互传在线 · 无需额外 VPN，手机将自动连接。"
            : service.RelayConfigured ? "异地互传正在连接或重试；局域网不受影响。" : "首次激活异地互传后，手机扫码即可自动连接；局域网不受影响。";
    }
    private async void ActivateRemoteClick(object sender, RoutedEventArgs args)
    {
        if (service is null || !Uri.TryCreate(RelayHostService.ProductionEndpoint, UriKind.Absolute, out var endpoint)) return;
        var dialog = new Window { Title = "首次激活异地互传", Owner = this, Width = 440, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, Background = Brushes.White };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "输入私人的激活码，仅需这一次，无需安装或登录其他软件。", TextWrapping = TextWrapping.Wrap });
        var password = new PasswordBox { Margin = new Thickness(0, 12, 0, 12), Padding = new Thickness(8) };
        panel.Children.Add(password);
        var activate = new Button { Content = "激活", IsDefault = true };
        activate.Click += (_,_) => dialog.DialogResult = true;
        panel.Children.Add(activate);
        dialog.Content = panel;
        if (dialog.ShowDialog() != true) return;
        string code = password.Password.Trim(); password.Clear();
        ActivateRemote.IsEnabled = false;
        try { await service.ActivateRelayAsync(endpoint, code, stopping.Token); StatusText.Text = "异地互传激活成功"; }
        catch (Exception e) { StatusText.Text = e.GetBaseException().Message; }
        finally { ActivateRemote.IsEnabled = true; UpdateRemoteHint(); }
    }
    private void AddressChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs args) =>
        Dispatcher.InvokeAsync(UpdateQr);
    private void UpdateQr()
    {
        if (!ready || service is null)
        { PairingQr.Source = null; PairingHint.Text = startupError.Length == 0 ? "正在准备服务…" : "服务未启动，请重试服务"; return; }
        string? address = Addresses.SelectedItem as string;
        if (string.IsNullOrEmpty(address) && service.RelayOnline) address = "127.0.0.1";
        if (string.IsNullOrEmpty(address))
        { PairingQr.Source = null; PairingHint.Text = "无可用网络地址，请连接网络后刷新"; return; }
        try
        {
            PairingQr.Source = PairingQrService.Render(service.Pairing(address));
            PairingHint.Text = $"在手机 App 中扫码 · {address}:{service.Port}";
        }
        catch (Exception e)
        {
            PairingQr.Source = null;
            PairingHint.Text = "二维码生成失败，可先复制链接，或刷新网络重试";
            StatusText.Text = "二维码生成失败：" + e.GetBaseException().Message;
        }
    }
    private void CopyPairing(object sender, RoutedEventArgs args)
    {
        if (!ready || service is null) return;
        var selection = Addresses.Text;
        if (!System.Net.IPAddress.TryParse(selection, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            if (!service.RelayOnline) { MessageBox.Show("请选择电脑 IPv4 地址，或确认异地互传已在线。"); return; }
            address = System.Net.IPAddress.Loopback;
        }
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
        if (service is null || sender is not FrameworkElement { DataContext: Row row } || !row.IsFile) return;
        var dialog = new SaveFileDialog { FileName = row.Item.Name }; if (dialog.ShowDialog() != true) return;
        try { File.Copy(service.Store.FilePath(row.Item), dialog.FileName, true); StatusText.Text="已保存文件"; } catch(Exception e) { MessageBox.Show(e.Message); }
    }
    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (closed) return;
        args.Cancel = true;
        if (closing) return;
        closing = true;
        stopping.Cancel();
        remoteStatus.Stop();
        try
        {
            if (service is not null) { await service.DisposeAsync(); service = null; }
            // Launch only after the listener is closed, so the new version can bind 17443.
            if (pendingUpdate is not null)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(pendingUpdate) { UseShellExecute = true });
        }
        catch (Exception e) { if (pendingUpdate is not null) MessageBox.Show(this, "新版不能自动启动。请手动运行：" + pendingUpdate + "\n" + e.Message); }
        finally { closed = true; Close(); }
    }
    public sealed record Row(TransferItem Item) { public bool IsOutgoing => Item.Direction == "pc"; public bool IsFile => Item.Kind == "file"; public string Time => Item.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"); public string Direction=>Item.Direction=="pc"?"电脑":"手机"; public string Kind=>Item.Kind=="file"?"文件":"文字"; public string Content=>Item.Kind=="file"?Item.Name:Item.Text; public string Size=>Item.Kind=="file"?$"{Item.Size:N0} B":""; }
}
