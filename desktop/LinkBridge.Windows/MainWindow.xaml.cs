using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Windows.Media.Imaging;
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
    private readonly HashSet<string> favorites = new();
    private readonly System.Windows.Threading.DispatcherTimer remoteStatus = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly string[] launchFiles;
    public MainWindow(string[]? launchFiles=null)
    {
        this.launchFiles=launchFiles??[];
        InitializeComponent();
        History.ItemsSource = rows;
        remoteStatus.Tick += (_,_) => UpdateRemoteHint();
        remoteStatus.Start();
    }
    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        await StartServiceAsync();
        _=Task.Run(()=>ExplorerShare.Listen(paths=>Dispatcher.InvokeAsync(()=>ReceiveExplorerShare(paths)).Task.Unwrap(),stopping.Token));
        if(launchFiles.Length>0)await ReceiveExplorerShare(launchFiles);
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
            try { var file = Path.Combine(service.Store.DirectoryPath,"favorites.txt"); if (File.Exists(file)) foreach(var id in File.ReadAllLines(file)) favorites.Add(id); } catch(IOException){}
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
    private void ShowAbout(object sender, RoutedEventArgs args)
    {
        var about = new AboutWindow { Owner = this };
        about.ShowDialog();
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
        var latest = service.Store.DisplayList().OrderBy(x => x.Item.Time)
            .ThenBy(x => x.Item.Id).ToArray();
        var ids = latest.Select(x => x.Item.Id).ToHashSet();
        for (int i = rows.Count - 1; i >= 0; i--)
            if (!ids.Contains(rows[i].Item.Id)) rows.RemoveAt(i);
        var known = rows.Select(x => x.Item.Id).ToHashSet();
        for (int i = 0; i < latest.Length; i++)
        {
            var next=latest[i];
            if (known.Add(next.Item.Id)) rows.Insert(i, MakeRow(next.Item,next.Progress,next.Pending));
            else if (i < rows.Count && rows[i].Item.Id == next.Item.Id)
            {
                var old=rows[i];
                if(old.Item.PreviewSha256!=next.Item.PreviewSha256 || old.IsPending!=next.Pending || old.Item!=next.Item)
                    rows[i]=MakeRow(next.Item,next.Progress,next.Pending);
                else old.UpdateProgress(next.Progress);
            }
        }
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
    private Row MakeRow(TransferItem item, TransferProgress? progress=null, bool pending=false)
    {
        BitmapSource? image = null;
        if (!pending && service is not null && item.Kind=="file") {
            if (item.PreviewSha256 is not null) image=MediaPreviewService.ReadImage(service.Store.PreviewPath(item));
            else if (TransferStore.MediaKind(item.Name)=="image") image=MediaPreviewService.ReadImage(service.Store.FilePath(item));
        }
        return new Row(item,image,progress,pending);
    }
    private async Task AddFile(string sourcePath,string name)
    {
        if (service is null) return;
        await using var source=File.OpenRead(sourcePath);StatusText.Text="正在准备文件…";
        var item=await service.Store.AddFileAsync(name,source,"pc",source.Length,null,stopping.Token);
        StatusText.Text="文件已准备";
        try {var preview=await MediaPreviewService.CreateAsync(sourcePath,name);if(preview.HasValue)service.Store.SetPreview(item.Id,preview.Value.Bytes,preview.Value.Duration);}
        catch { /* Original data remains available. */ }
    }
    private void EnableExplorerShare(object sender,RoutedEventArgs args)
    {
        try { ExplorerShare.Enable(); MessageBox.Show(this,"已启用。资源管理器中选中文件，右键 → 发送到 → LinkBridge。","Windows 文件分享"); }
        catch(Exception e){MessageBox.Show(this,"无法启用发送到："+e.GetBaseException().Message);}
    }
    private async Task ReceiveExplorerShare(string[] files)
    {
        if(closing)return;
        if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
        Activate();
        if(!ready){MessageBox.Show(this,"连接服务尚未启动，请先重试服务。");return;}
        if(sendingDroppedFiles){MessageBox.Show(this,"正在准备其他文件，请稍后再试。");return;}
        if(MessageBox.Show(this,$"将这 {files.Length} 个文件发送给当前已配对手机？","来自 Windows 文件分享",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        await SendDroppedFiles(files);
    }
    private bool sendingDroppedFiles;
    private void OnFileDragOver(object sender, DragEventArgs args)
    {
        if (!args.Data.GetDataPresent(DataFormats.FileDrop)) return;
        args.Effects = ready && !sendingDroppedFiles ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }
    private async void OnFileDrop(object sender, DragEventArgs args)
    {
        if (!args.Data.GetDataPresent(DataFormats.FileDrop)) return;
        args.Handled = true;
        if (!ready || sendingDroppedFiles || args.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        await SendDroppedFiles(paths);
    }
    private async Task SendDroppedFiles(string[] paths)
    {
        sendingDroppedFiles = true;
        try {
            var files = paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (files.Length == 0) { StatusText.Text = "请拖入文件（不支持文件夹）"; return; }
            int done=0, failed=0;
            foreach (var path in files)
            {
                try { await AddFile(path, Path.GetFileName(path)); done++; }
                catch (Exception) { failed++; }
            }
            StatusText.Text = $"拖拽发送：{done} 个文件已准备，{failed} 个失败";
        } finally { sendingDroppedFiles = false; }
    }
    private void DeleteRecord(object sender, RoutedEventArgs args)
    {
        if (service is null || sender is not FrameworkElement { DataContext: Row row } || row.IsPending) return;
        if (MessageBox.Show(this,"手机和当前电脑的这条聊天记录将同步删除，原文件和另存文件保留。","删除记录",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes) return;
        try { service.Store.DeleteRecord(row.Item.Id); favorites.Remove(row.Item.Id); PersistFavorites(); RefreshHistory(); }
        catch(Exception e) { StatusText.Text=e.GetBaseException().Message; }
    }
    private void ClearRecords(object sender, RoutedEventArgs args)
    {
        if (service is null) return;
        if (MessageBox.Show(this,"确定清空当前会话的全部记录？手机同步更新，原文件和另存文件保留。","清空记录",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes) return;
        try { var count=service.Store.ClearRecords();favorites.Clear();PersistFavorites();RefreshHistory();StatusText.Text=$"已清空 {count} 条记录"; }
        catch(Exception e) { StatusText.Text=e.GetBaseException().Message; }
    }
    private void PersistFavorites()
    {
        if(service is not null)File.WriteAllLines(Path.Combine(service.Store.DirectoryPath,"favorites.txt"),favorites);
    }
    private async Task PickFiles(string filter, bool camera=false)
    {
        if(service is null)return;
        var dialog=new OpenFileDialog{Filter=filter,Multiselect=true};
        if(camera){var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),"Camera Roll");if(Directory.Exists(path))dialog.InitialDirectory=path;}
        if(dialog.ShowDialog()!=true)return;
        try{foreach(var path in dialog.FileNames)await AddFile(path,Path.GetFileName(path));}
        catch(Exception e){StatusText.Text="发送失败："+e.Message;}
    }
    private async void SendFile(object sender,RoutedEventArgs args)=>await PickFiles("所有文件|*.*");
    private void ToggleAttachmentPanel(object sender,RoutedEventArgs args)=>AttachmentPanel.Visibility=AttachmentPanel.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;
    private string[]? PromptFields(string title, params string[] labels)
    {
        var dialog=new Window{Title=title,Owner=this,Width=390,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize};
        var panel=new StackPanel{Margin=new Thickness(18)};
        var fields=new List<TextBox>();
        foreach(var label in labels){panel.Children.Add(new TextBlock{Text=label,Margin=new Thickness(0,7,0,3)});var box=new TextBox{Padding=new Thickness(7)};fields.Add(box);panel.Children.Add(box);}
        var send=new Button{Content="发送",IsDefault=true,Padding=new Thickness(10),Margin=new Thickness(0,12,0,0)};
        send.Click+=(_,_)=>dialog.DialogResult=true;panel.Children.Add(send);dialog.Content=panel;
        return dialog.ShowDialog()==true?fields.Select(x=>x.Text.Trim()).ToArray():null;
    }
    private static string EscapeVCard(string s)=>s.Replace("\\","\\\\").Replace(";","\\;").Replace(",","\\,").Replace("\r\n","\\n").Replace("\n","\\n").Replace("\r","\\n");
    private async Task SendTextCard(string name,string content)
    {
        if(service is null)return;
        byte[] bytes=Encoding.UTF8.GetBytes(content);
        await using var input=new MemoryStream(bytes);await service.Store.AddFileAsync(name,input,"pc",bytes.Length,null,stopping.Token);
    }
    private async void AttachmentAction(object sender,RoutedEventArgs args)
    {
        AttachmentPanel.Visibility=Visibility.Collapsed;
        if(service is null||sender is not FrameworkElement{Tag:string kind})return;
        try{
            switch(kind)
            {
                case "photos":await PickFiles("照片与视频|*.jpg;*.jpeg;*.png;*.gif;*.webp;*.bmp;*.heic;*.mp4;*.mov;*.m4v;*.webm|所有文件|*.*");break;
                case "camera":await PickFiles("相机照片和视频|*.jpg;*.jpeg;*.png;*.mp4;*.mov|所有文件|*.*",true);break;
                case "music":case "voice":await PickFiles("音频文件|*.mp3;*.aac;*.m4a;*.wav;*.flac;*.ogg|所有文件|*.*");break;
                case "files":await PickFiles("所有文件|*.*");break;
                case "location":
                    var coords=PromptFields("分享位置","纬度（-90 至 90）","经度（-180 至 180）");
                    if(coords is null)break;
                    if(!double.TryParse(coords[0],NumberStyles.Float,CultureInfo.InvariantCulture,out var lat)||!double.TryParse(coords[1],NumberStyles.Float,CultureInfo.InvariantCulture,out var lon)||!double.IsFinite(lat)||!double.IsFinite(lon)||Math.Abs(lat)>90||Math.Abs(lon)>180)throw new FormatException("请输入有效坐标");
                    await SendTextCard("位置.geojson",JsonSerializer.Serialize(new{type="Feature",geometry=new{type="Point",coordinates=new[]{lon,lat}},properties=new{name="分享的位置"}}));break;
                case "contact":
                    var card=PromptFields("发送个人名片","姓名","电话","邮箱");
                    if(card is null)break;
                    if(string.IsNullOrWhiteSpace(card[0]))throw new FormatException("请输入姓名");
                    string name=string.Concat(card[0].Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'_':c));
                    await SendTextCard(name+".vcf","BEGIN:VCARD\r\nVERSION:3.0\r\nFN:"+EscapeVCard(card[0])+"\r\nN:"+EscapeVCard(card[0])+";;;;\r\nTEL;TYPE=CELL:"+EscapeVCard(card[1])+"\r\nEMAIL:"+EscapeVCard(card[2])+"\r\nEND:VCARD\r\n");break;
                case "favorites":
                    var list=rows.Where(r=>favorites.Contains(r.Item.Id)).ToArray();
                    var dlg=new Window{Title="收藏 · 选择重发",Owner=this,Width=420,Height=420,WindowStartupLocation=WindowStartupLocation.CenterOwner};
                    var stack=new DockPanel{Margin=new Thickness(12)};
                    var button=new Button{Content="重发选中内容",Padding=new Thickness(10),Margin=new Thickness(0,8,0,0)};
                    DockPanel.SetDock(button,Dock.Bottom);stack.Children.Add(button);
                    var box=new ListBox{ItemsSource=list,DisplayMemberPath="Content"};stack.Children.Add(box);
                    button.Click+=(_,_)=>{if(box.SelectedItem is Row)dlg.DialogResult=true;};
                    dlg.Content=stack;if(dlg.ShowDialog()==true&&box.SelectedItem is Row row){if(row.IsFile)await AddFile(service.Store.FilePath(row.Item),row.Item.Name);else service.Store.AddText(row.Item.Text,"pc");}break;
            }
        }catch(Exception e){StatusText.Text=e.GetBaseException().Message;}
    }
    private void ToggleFavorite(object sender,RoutedEventArgs args)
    {
        if(service is null||sender is not FrameworkElement{DataContext:Row row})return;
        bool added=favorites.Add(row.Item.Id);if(!added)favorites.Remove(row.Item.Id);
        try{File.WriteAllLines(Path.Combine(service.Store.DirectoryPath,"favorites.txt"),favorites);StatusText.Text=added?"已收藏":"已取消收藏";}catch(Exception e){StatusText.Text=e.Message;}
    }
    private async void OpenMedia(object sender,RoutedEventArgs args)
    {
        if(service is null||sender is not FrameworkElement{DataContext:Row row}||!row.IsFile||row.IsPending)return;
        try{
            var item=row.Item;var path=service.Store.FilePath(item);var kind=TransferStore.MediaKind(item.Name);
            if(kind is "image" or "video" or "audio"){await MediaPreviewService.ShowAsync(this,path,item);return;}
            if(kind=="location"&&item.Size<=4096){
                using var doc=JsonDocument.Parse(File.ReadAllText(path));
                var c=doc.RootElement.GetProperty("geometry").GetProperty("coordinates");
                var lat=c[1].GetDouble();var lon=c[0].GetDouble();
                if(!double.IsFinite(lat)||!double.IsFinite(lon)||Math.Abs(lat)>90||Math.Abs(lon)>180)throw new FormatException("坐标无效");
                if(MessageBox.Show(this,$"纬度 {lat:F6}，经度 {lon:F6}。是否在地图中打开？","分享的位置",MessageBoxButton.YesNo)==MessageBoxResult.Yes){
                    var url="https://maps.google.com/maps?q="+Uri.EscapeDataString(FormattableString.Invariant($"{lat},{lon}"));
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url){UseShellExecute=true});
                }return;
            }
            if(kind=="contact"&&item.Size<=8192){if(MessageBox.Show(this,File.ReadAllText(path)+"\n是否保存名片？","个人名片",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;}
            SaveFile(sender,args);
        }catch(Exception e){MessageBox.Show(this,"无法预览："+e.GetBaseException().Message);}
    }
    private async void OpenFileLocation(object sender,RoutedEventArgs args)
    {
        if(service is null || sender is not FrameworkElement { DataContext: Row row } || !row.IsFile || row.IsPending)return;
        try{
            var path=await service.Store.RevealNamedFileAsync(row.Item.Id,stopping.Token);
            var explorer=new System.Diagnostics.ProcessStartInfo("explorer.exe"){UseShellExecute=true};
            explorer.Arguments="/select,\""+path+"\"";
            System.Diagnostics.Process.Start(explorer);
        }catch(Exception e){StatusText.Text="无法打开文件位置："+e.GetBaseException().Message;}
    }
    private void SaveFile(object sender, RoutedEventArgs args)
    {
        if (service is null || sender is not FrameworkElement { DataContext: Row row } || !row.IsFile || row.IsPending) return;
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
    public sealed class Row : INotifyPropertyChanged
    {
        public Row(TransferItem item, BitmapSource? preview=null, TransferProgress? progress=null, bool pending=false)
        {Item=item;Preview=preview;State=progress;IsPending=pending;}
        public TransferItem Item {get;}
        public BitmapSource? Preview {get;}
        public bool IsPending {get;}
        public TransferProgress? State {get;private set;}
        public bool HasProgress=>State is not null;
        public double ProgressValue=>State?.Percent??0;
        public string ProgressLabel=>State is null?"":State.Label+(State.Active?$" {State.Percent:F0}%":"");
        public event PropertyChangedEventHandler? PropertyChanged;
        public void UpdateProgress(TransferProgress? next)
        {
            if(State==next)return;State=next;
            foreach(var property in new[]{nameof(HasProgress),nameof(ProgressValue),nameof(ProgressLabel)})
                PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(property));
        }
        public bool IsOutgoing=>Item.Direction=="pc";
        public bool IsFile=>Item.Kind=="file";
        public string MediaKind=>TransferStore.MediaKind(Item.Name);
        public bool IsVisualMedia=>IsFile&&(MediaKind=="image"||MediaKind=="video");
        public bool IsVideo=>MediaKind=="video";
        public string Duration=>Item.DurationSeconds is int d?$"{d/60}:{d%60:00}":"";
        public string Time=>Item.Time.ToLocalTime().ToString("MM-dd HH:mm");
        public string Direction=>IsOutgoing?"电脑":"手机";
        public string Content=>IsFile?Item.Name:Item.Text;
        public string Size=>!IsFile?"":Item.Size<1024?$"{Item.Size} B":Item.Size<1048576?$"{Item.Size/1024.0:F1} KB":$"{Item.Size/1048576.0:F1} MB";
        public string Icon=>MediaKind switch{"audio"=>"♫","contact"=>"♙","location"=>"⬤","image"=>"▧","video"=>"▶",_=>"▤"};
    }
}
