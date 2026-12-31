using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;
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
    private string? phoneId;
    private bool syncingPhones,hasShownPhone,pastingAttachments;
    private string phoneSignature="";
    private int historyScrollGeneration;
    private readonly ConnectionNoticeTracker presenceNotices=new();
    private string? presenceConversation;
    private readonly System.Windows.Threading.DispatcherTimer connectionToastTimer =
        new(){Interval=ConnectionNoticeTracker.DisplayDuration};
    private readonly Dictionary<string,string> drafts=new();
    private TransferStore? CurrentStore=>phoneId is null?null:phoneId.StartsWith("group:")?service?.Groups.Find(phoneId[6..])?.Store:service?.Phones.Find(phoneId);
    private TransferStore RequireStore()=>CurrentStore??throw new InvalidOperationException("请先选择一台手机（扫码连接后显示）");
    private string startupError = "";
    private readonly ObservableCollection<Row> rows = new();
    private readonly HashSet<string> favorites = new();
    private readonly System.Windows.Threading.DispatcherTimer remoteStatus = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly string[] launchFiles;
    private readonly bool uiSmokeMode;
    public MainWindow(string[]? launchFiles=null,bool uiSmokeMode=false)
    {
        this.launchFiles=launchFiles??[];this.uiSmokeMode=uiSmokeMode;
        InitializeComponent();
        EncryptionVersionText.Text=$"HTTPS 加密 · v{UpdateService.CurrentVersion}";
        Phones.ContextMenu=CreateChatMenu();
        History.ItemsSource = rows;
        DataObject.AddPastingHandler(MessageInput, OnMessagePasting);
        remoteStatus.Tick += (_,_) => {UpdateRemoteHint();RefreshPhones();};
        remoteStatus.Start();
        connectionToastTimer.Tick+=(_,_)=>HideConnectionToast();
    }
    private ContextMenu CreateChatMenu()
    {
        // Avoid event connections in a style Setter.Value. On Windows the
        // compiled BAML may resolve that connection against the wrong type.
        var menu=new ContextMenu();
        void Add(string label,RoutedEventHandler handler){var entry=new MenuItem{Header=label};entry.Click+=handler;menu.Items.Add(entry);}
        Add("修改备注",RenamePhone);Add("设置联系人分组",CategorizePhone);Add("管理群成员",ManageGroup);Add("移出会话列表（归档）",ArchivePhone);
        menu.Opened+=(_,_)=>{var selected=Phones.SelectedItem as ChatEntry;
            ((MenuItem)menu.Items[0]).IsEnabled=selected is {IsGroup:false}&&selected.Id!=PhoneDirectory.LegacyId;
            ((MenuItem)menu.Items[1]).IsEnabled=((MenuItem)menu.Items[0]).IsEnabled;
            ((MenuItem)menu.Items[2]).IsEnabled=selected is {IsGroup:true};
            ((MenuItem)menu.Items[3]).IsEnabled=selected is {IsGroup:false,Online:false}&&selected.Id!=PhoneDirectory.LegacyId;};
        return menu;
    }
    internal async Task VerifyUiAsync(string directory)
    {
        if(!uiSmokeMode)throw new InvalidOperationException("Test mode only");
        await using var fixture=new LinkService(directory,17449);
        service=fixture;
        try {
            string a=new('a',64),b=new('b',64);
            using(fixture.Phones.Begin(a,"android",true,out _)){}
            using(fixture.Phones.Begin(b,"ios",true,out _)){}
            fixture.Phones.Categorize(PhoneDirectory.DeviceId(a),"工作");
            var group=fixture.Groups.Save(null,"启动测试群",[PhoneDirectory.DeviceId(a),PhoneDirectory.DeviceId(b)]);
            group.Store.AddText("界面启动测试","pc");
            RefreshPhones();
            Phones.SelectedItem=Phones.Items.Cast<ChatEntry>().Single(x=>x.Id=="group:"+group.Id);
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if(EncryptionVersionText.Text!=$"HTTPS 加密 · v{UpdateService.CurrentVersion}"||!IsLoaded||!IsVisible||Phones.Items.Count!=3||rows.Count!=1||!ChatTitle.Text.StartsWith("启动测试群")||Phones.ContextMenu?.Items.Count!=4)
                throw new InvalidOperationException("Main-window/group UI smoke test failed");
            ready = true;
            await VerifyAttachmentUiAsync(directory, fixture, group.Store);
            await VerifyChatArchiveAndScrollAsync(fixture,a,b);
            await VerifyConnectionToastAsync();
        } finally { ready=false;service=null;remoteStatus.Stop();HideConnectionToast(); }
    }
    // Invoked by the real packaged --smoke-ui path on Windows.
    private async Task VerifyChatArchiveAndScrollAsync(LinkService fixture,string a,string b)
    {
        string aid=PhoneDirectory.DeviceId(a),bid=PhoneDirectory.DeviceId(b);
        var store=fixture.Phones.Find(aid)!;
        var other=fixture.Phones.Find(bid)!;
        // Populate the visible conversation with enough rows to exercise scroll.
        for(int i=0;i<70;i++)store.AddText("scroll-test "+i,"phone");
        RefreshPhones();Phones.SelectedItem=Phones.Items.Cast<ChatEntry>().Single(x=>x.Id==aid);
        RefreshHistory();
        async Task Layout()=>await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        await Layout();
        var scroll=FindDescendant<ScrollViewer>(History)??throw new InvalidOperationException("History scroll viewer missing");
        if(scroll.ScrollableHeight<=2||scroll.VerticalOffset<scroll.ScrollableHeight-1)
            throw new InvalidOperationException("Initial selected conversation did not follow latest");
        scroll.ScrollToTop();await Layout();
        var last=store.List().First();
        store.Report(last.Id,"状态变化",1,2,true);RefreshHistory();await Layout();
        if(scroll.VerticalOffset>1)throw new InvalidOperationException("Progress unexpectedly moved current conversation");
        other.AddText("other conversation test","phone");RefreshPhones();RefreshHistory();await Layout();
        if(phoneId!=aid||scroll.VerticalOffset>1)throw new InvalidOperationException("Another conversation stole the current scroll position");
        store.AddText("new incoming scroll test","phone");RefreshHistory();await Layout();
        if(scroll.VerticalOffset<scroll.ScrollableHeight-1)throw new InvalidOperationException("New incoming did not jump to latest");
        // Start an isolated persisted directory with an archived peer, then
        // use the actual MainWindow controls to verify filtering and restoration.
        var syntheticClock=DateTimeOffset.UtcNow;
        var archiveRoot=Path.Combine(store.DirectoryPath,"archive-ui-fixture");
        var prep=new PhoneDirectory(Path.Combine(archiveRoot,"Phones"),new TransferStore(Path.Combine(archiveRoot,"Transfers")),()=>syntheticClock);
        string testCredential=new string('c',64);
        string testId=PhoneDirectory.DeviceId(testCredential);
        using(prep.Begin(testCredential,"android",true,out var archiveStore))
            archiveStore.AddText("preserved archived message","phone");
        using(prep.Begin(new string('d',64),"ios",true,out _)){}
        syntheticClock+=PhoneDirectory.OfflineAfter+TimeSpan.FromSeconds(1);
        prep.Archive(testId);
        await using var archiveHost=new LinkService(archiveRoot,17450);
        try
        {
            service=archiveHost;phoneId=null;phoneSignature="";rows.Clear();RefreshPhones();await Layout();
            if(Phones.Items.Count!=1||Phones.Items.Cast<ChatEntry>().Any(x=>x.Id==testId)||!ArchivedChatButton.Content.ToString()!.Contains("(1)"))
                throw new InvalidOperationException("Offline archive fixture not hidden from actual conversation list");
            archiveHost.Phones.Restore(testId);
            RefreshPhones();Phones.SelectedItem=Phones.Items.Cast<ChatEntry>().Single(x=>x.Id==testId);await Layout();
            if(Phones.Items.Count!=2||!ArchivedChatButton.Content.ToString()!.Contains("(0)")||rows.Single().Content!="preserved archived message")
                throw new InvalidOperationException("Restored conversation did not show its original history");
        }
        finally{service=fixture;phoneId=null;phoneSignature="";rows.Clear();RefreshPhones();}
    }
    private async Task VerifyConnectionToastAsync()
    {
        // Keep the real timer and overlay; pause only the unrelated status polling
        // during these synthetic observations in the packaged Windows smoke mode.
        remoteStatus.Stop();
        var online=new ChatEntry("synthetic","手机验证","未分组","在线",true,false,PhonePresence.Online);
        UpdateConversationPresence(null);UpdateConversationPresence(online);
        if(ConnectionToast.Visibility!=Visibility.Collapsed||ChatConnectionStatus.Text!="手机在线")throw new InvalidOperationException("Opening online chat should be quiet");
        UpdateConversationPresence(online with{Presence=PhonePresence.Checking});
        if(!ChatConnectionStatus.Text.Contains("待确认")||ConnectionToast.Visibility!=Visibility.Collapsed)throw new InvalidOperationException("Unconfirmed device status is not honest");
        var offline=online with{Presence=PhonePresence.Offline,Online=false};
        UpdateConversationPresence(offline);
        await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if(ConnectionToast.Visibility!=Visibility.Visible||ConnectionToastText.Text!="手机已离线"||ConnectionToast.IsHitTestVisible||
            !connectionToastTimer.IsEnabled||connectionToastTimer.Interval!=TimeSpan.FromSeconds(5))
            throw new InvalidOperationException("Centered five-second offline notice missing");
        var grid=(FrameworkElement)VisualTreeHelper.GetParent(ConnectionToast);
        var center=ConnectionToast.TranslatePoint(new Point(ConnectionToast.ActualWidth/2,ConnectionToast.ActualHeight/2),grid);
        if(Math.Abs(center.X-grid.ActualWidth/2)>1||Math.Abs(center.Y-grid.ActualHeight/2)>1)throw new InvalidOperationException("Connection notice not centered");
        await Task.Delay(5500);
        UpdateConversationPresence(offline);
        if(ConnectionToast.Visibility!=Visibility.Collapsed||connectionToastTimer.IsEnabled||!ChatConnectionStatus.Text.Contains("手机已离线"))
            throw new InvalidOperationException("Notice did not expire, duplicate restarted timer, or persistent status missing");
        UpdateConversationPresence(online);
        if(ConnectionToast.Visibility!=Visibility.Visible||ConnectionToastText.Text!="手机连接已恢复")throw new InvalidOperationException("Recovery notification missing");
        UpdateConversationPresence(online with{Id="other"});
        if(ConnectionToast.Visibility!=Visibility.Collapsed||connectionToastTimer.IsEnabled)throw new InvalidOperationException("Switch conversation did not clear notice");
        UpdateConversationPresence(null);
    }
    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        if(uiSmokeMode)return;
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
            try{service.RestoreCustomRelay();}catch{/* Custom configuration never blocks LAN or free relay. */}
            service.Phones.Changed += () => Dispatcher.InvokeAsync(()=>{RefreshPhones();RefreshHistory();});
            service.Groups.Changed += () => Dispatcher.InvokeAsync(()=>{RefreshPhones();RefreshHistory();});
            ready = true;
            RetryButton.Visibility = Visibility.Collapsed;
            StatusText.Text = $"连接服务正常 · HTTPS {service.Port}";
            if (DesktopShortcutService.TryPointTo(Environment.ProcessPath, Version.Parse(UpdateService.CurrentVersion), out var shortcutError) == false)
                StatusText.Text += " · 桌面快捷方式未更新：" + shortcutError;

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
            try { RefreshPhones(); RefreshHistory(); }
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
            if (ShowUpdateChoice(update))
                await DownloadUpdateAsync(update);
        }
        catch (Exception e) { if (manual && !closed) MessageBox.Show(this, "检查更新失败，请稍后重试：" + e.Message, "检查更新"); }
        finally { checkingUpdate = false; if (!closed && !closing) { UpdateButton.IsEnabled = true; UpdateButton.Content = "检查更新"; } }
    }
    private bool ShowUpdateChoice(UpdateInfo update)
    {
        var dialog=new Window{Title="发现新版本",Owner=this,Width=620,SizeToContent=SizeToContent.Height,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize};
        var panel=new StackPanel{Margin=new Thickness(22)};
        panel.Children.Add(new TextBlock{Text=$"LinkBridge {update.Version}",FontSize=23,FontWeight=FontWeights.SemiBold});
        panel.Children.Add(new TextBlock{Text=$"当前版本 {UpdateService.CurrentVersion} · 安装包 {update.Size/1048576.0:F1} MB",Margin=new Thickness(0,6,0,14)});
        panel.Children.Add(new TextBlock{Text="官方下载地址（可复制到 Free Download Manager 或浏览器）",TextWrapping=TextWrapping.Wrap});
        var address=new TextBox{Text=update.Download.AbsoluteUri,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Padding=new Thickness(9),Margin=new Thickness(0,6,0,10)};
        panel.Children.Add(address);
        panel.Children.Add(new TextBlock{Text="SHA-256 完整性校验值",Margin=new Thickness(0,2,0,4)});
        panel.Children.Add(new TextBox{Text=update.Sha256,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Padding=new Thickness(7)});
        panel.Children.Add(new TextBlock{Text="应用内下载会自动验证并提示启动新版。使用外部下载器时，请下载完整安装包再关闭旧版运行。",TextWrapping=TextWrapping.Wrap,Foreground=Brushes.DarkSlateGray,Margin=new Thickness(0,12,0,0)});
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,18,0,0)};
        Button Make(string label){var b=new Button{Content=label,Padding=new Thickness(12,8,12,8),Margin=new Thickness(5,0,0,0)};buttons.Children.Add(b);return b;}
        var copy=Make("复制地址");copy.Click+=(_,_)=>{try{Clipboard.SetText(update.Download.AbsoluteUri);copy.Content="已复制";}catch{address.Focus();address.SelectAll();}};
        var browser=Make("浏览器下载");browser.Click+=(_,_)=>{try{System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(update.Download.AbsoluteUri){UseShellExecute=true});dialog.Close();}catch{address.Focus();address.SelectAll();}};
        var later=Make("稍后");later.Click+=(_,_)=>dialog.Close();
        var automatic=Make("应用内下载");automatic.Background=new SolidColorBrush(Color.FromRgb(39,102,210));automatic.Foreground=Brushes.White;
        automatic.Click+=(_,_)=>dialog.DialogResult=true;
        panel.Children.Add(buttons);dialog.Content=panel;
        return dialog.ShowDialog()==true;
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
            if (!closing)
            {
                if (e is InvalidDataException) MessageBox.Show(this, "安装包未通过安全校验，已停止更新并保留原版本。请稍后重新检查更新。\n"+e.Message,"更新校验失败",MessageBoxButton.OK,MessageBoxImage.Warning);
                else ShowDownloadFallback(update.Download, e.GetBaseException().Message);
            }
            return;
        }
        if (closing) return;
        UpdateButton.Content = "下载完成";
        bool shortcutOk = DesktopShortcutService.TryPointTo(path, update.Version, out var shortcutError);
        string shortcutStatus = shortcutOk ? "桌面 LinkBridge 快捷方式已就绪。" : "桌面快捷方式未更新，原快捷方式已保留：" + shortcutError;
        var answer = MessageBox.Show(this,
            $"新版已下载并通过 SHA-256 完整性校验。\n{path}\n{shortcutStatus}\n\n是否关闭旧程序、立即运行新版？",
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
    public sealed record ChatEntry(string Id,string Name,string Category,string Detail,bool Online,bool IsGroup,PhonePresence Presence)
    {
        public string Avatar=>IsGroup?"群":Name.Length==0?"手":Name[..1];
        public string AvatarColor=>IsGroup?"#438C74":"#5687B5";
        public string StatusColor=>Presence==PhonePresence.Online?"#26AD72":Presence==PhonePresence.Checking?"#D68A24":"#9AA3AE";
        public string Display=>Name+" · "+(IsGroup?Detail.Split(" · ")[0]:Presence==PhonePresence.Online?"在线":Presence==PhonePresence.Checking?"连接待确认":"离线");
    }
    private void SelectContextChat(object sender,System.Windows.Input.MouseButtonEventArgs e)
    {
        if(e.OriginalSource is DependencyObject element&&ItemsControl.ContainerFromElement(Phones,element) is ListBoxItem item)item.IsSelected=true;
        else e.Handled=true;
    }
    private void SearchChatsChanged(object sender,TextChangedEventArgs e){phoneSignature="";RefreshPhones();}
    private void RefreshPhones()
    {
        if(service is null||closing)return;
        var phones=service.Phones.List();
        string Summary(TransferStore store,string status){
            var item=store.List().FirstOrDefault();
            return status+(item==null?"":" · "+(item.Kind=="file"?"[文件] "+item.Name:item.Text.Replace("\r"," ").Replace("\n"," ")));
        }
        ArchivedChatButton.Content=$"已归档 ({phones.Count(p=>p.Archived)})";
        string PresenceText(PhonePresence p)=>p==PhonePresence.Online?"在线":p==PhonePresence.Checking?"连接待确认":"离线";
        PhonePresence GroupPresence(string[] members)
        {
            var presence=phones.Where(p=>members.Contains(p.Id)).Select(p=>p.Presence).ToArray();
            return presence.Contains(PhonePresence.Online)?PhonePresence.Online:
                presence.Contains(PhonePresence.Checking)?PhonePresence.Checking:PhonePresence.Offline;
        }
        var devices=phones.Where(p=>!p.Archived).Select(p=>new ChatEntry(p.Id,p.Name,p.Category,Summary(p.Store,PresenceText(p.Presence)),p.Online,false,p.Presence))
          .Concat(service.Groups.List().Select(g=>new ChatEntry("group:"+g.Id,g.Name,"群聊",Summary(g.Store,$"{g.Members.Length+1} 人"),phones.Any(p=>g.Members.Contains(p.Id)&&p.Online),true,GroupPresence(g.Members)))).ToArray();
        var search=SearchChats.Text.Trim();
        var visible=devices.Where(p=>p.Name.Contains(search,StringComparison.CurrentCultureIgnoreCase)).OrderBy(p=>p.Category).ThenBy(p=>p.Name).ToArray();
        var signature=search+"|"+string.Join("|",visible.Select(p=>$"{p.Id}:{p.Online}:{p.Presence}:{p.Name}:{p.Category}:{p.Detail}"));
        // The current conversation's cloud state can change without a new row or
        // device presence change. Always update independently of list rebuilding.
        if(signature==phoneSignature){UpdateConversationPresence(devices.FirstOrDefault(p=>p.Id==phoneId));return;}
        phoneSignature=signature;
        syncingPhones=true;
        try{
            var view=new ListCollectionView(visible);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ChatEntry.Category)));
            Phones.ItemsSource=view;
            Phones.SelectedItem=visible.FirstOrDefault(p=>p.Id==phoneId);
        }finally{syncingPhones=false;}
        if(phoneId is not null&&!devices.Any(p=>p.Id==phoneId)){
            drafts[phoneId]=MessageInput.Text;phoneId=null;MessageInput.Clear();rows.Clear();
        }
        if(!hasShownPhone&&phones.Any(p=>p.Id!=PhoneDirectory.LegacyId)){hasShownPhone=true;PairingSection.IsExpanded=false;}
        if(phoneId is null&&visible.Length==1&&visible[0].Id!=PhoneDirectory.LegacyId)Phones.SelectedIndex=0;
        UpdateConversationPresence(devices.FirstOrDefault(p=>p.Id==phoneId));
    }
    private void PhoneChanged(object sender,SelectionChangedEventArgs e)
    {
        if(syncingPhones||Phones.SelectedItem is not ChatEntry phone)return;
        if(phoneId==phone.Id)return;
        if(phoneId is not null)drafts[phoneId]=MessageInput.Text;
        phoneId=phone.Id;
        MessageInput.Text=drafts.GetValueOrDefault(phone.Id,"");
        UpdateConversationPresence(phone);
        rows.Clear();RefreshHistory();
    }
    private void UpdateConversationPresence(ChatEntry? entry)
    {
        string? id=entry?.Id;
        if(id!=presenceConversation){presenceConversation=id;HideConnectionToast();}
        ChatTitle.Text=entry is null?"请选择会话":entry.IsGroup?entry.Display:entry.Name;
        var presence=entry?.Presence??PhonePresence.Offline;
        string text;
        if(entry is null)text="请选择会话查看连接状态";
        else if(entry.IsGroup)text=presence==PhonePresence.Online?"有群成员在线 · 群聊不支持云端暂存":
            presence==PhonePresence.Checking?"群成员连接待确认 · 群聊不支持云端暂存":"群成员均离线 · 群聊不支持云端暂存";
        else
        {
            var device=presence==PhonePresence.Online?"手机在线":
                presence==PhonePresence.Checking?"手机连接待确认 · 等待响应":"手机已离线";
            var cloud=service?.OfflineAvailabilityFor(entry.Id)??CloudMailboxAvailability.Disabled;
            if(presence==PhonePresence.Online)text=device;
            else text=device+" · "+(cloud switch{
                CloudMailboxAvailability.Available=>"云端暂存可用",
                CloudMailboxAvailability.NeedsFirstConnection=>"离线暂存需手机先连接一次",
                CloudMailboxAvailability.Checking=>"云端暂存状态待确认，消息保留本地",
                CloudMailboxAvailability.CapacityFull=>"云端容量暂不足，消息保留本地",
                CloudMailboxAvailability.Unavailable=>"云端暂存暂不可用，消息保留本地",
                _=>"未启用云端暂存，消息保留本地"
            });
        }
        ChatConnectionStatus.Text=text;
        ChatConnectionStatus.Foreground=entry is null?Brushes.SlateGray:presence==PhonePresence.Online?
            Brushes.ForestGreen:presence==PhonePresence.Checking?Brushes.DarkGoldenrod:Brushes.DimGray;
        // Legacy shared history is not one identifiable device; do not emit a
        // misleading per-device disconnect notice for it.
        var notice=presenceNotices.Observe(id,entry?.IsGroup==true||id==PhoneDirectory.LegacyId,presence);
        if(notice is not null)ShowConnectionToast(notice);
    }
    private void ShowConnectionToast(string message)
    {
        // Centered, single visual overlay; never a modal popup or focus grab.
        connectionToastTimer.Stop();ConnectionToastText.Text=message;
        ConnectionToast.Visibility=Visibility.Visible;connectionToastTimer.Start();
    }
    private void HideConnectionToast()
    {
        connectionToastTimer.Stop();ConnectionToast.Visibility=Visibility.Collapsed;
        ConnectionToastText.Text="";
    }
    private void ArchivePhone(object sender,RoutedEventArgs args)
    {
        if(service is null||Phones.SelectedItem is not ChatEntry {IsGroup:false,Online:false} phone||phone.Id==PhoneDirectory.LegacyId)return;
        if(MessageBox.Show(this,$"将离线设备「{phone.Name}」移出会话列表？\n聊天记录、文件、配对密钥及群成员关系均会保留。可从「已归档」恢复；设备重新连接或收到新消息时也会自动恢复。","移出会话列表",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        try{service.Phones.Archive(phone.Id);RefreshPhones();RefreshHistory();}
        catch(Exception ex){StatusText.Text=ex.Message;}
    }
    private void RestoreArchivedChats(object sender,RoutedEventArgs args)
    {
        if(service is null)return;
        var directory=service.Phones;
        var archived=directory.Archived();
        if(archived.Length==0){StatusText.Text="没有已归档的会话";return;}
        var dialog=new Window{Title="已归档的设备会话",Owner=this,Width=430,Height=370,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var panel=new DockPanel{Margin=new Thickness(16)};
        var hint=new TextBlock{Text="聊天记录和文件仍然保留。请选择需要恢复到会话列表的设备。",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,12)};
        DockPanel.SetDock(hint,Dock.Top);panel.Children.Add(hint);
        var restore=new Button{Content="恢复到会话列表",IsDefault=true,Padding=new Thickness(12,8,12,8),Margin=new Thickness(0,12,0,0)};
        DockPanel.SetDock(restore,Dock.Bottom);panel.Children.Add(restore);
        var list=new ListBox{ItemsSource=archived,DisplayMemberPath=nameof(PhoneDirectory.Phone.Display),SelectedIndex=0};
        panel.Children.Add(list);
        restore.Click+=(_,_)=>{
            if(list.SelectedItem is not PhoneDirectory.Phone phone)return;
            try{directory.Restore(phone.Id);dialog.DialogResult=true;SearchChats.Clear();RefreshPhones();
                Phones.SelectedItem=Phones.Items.Cast<ChatEntry>().FirstOrDefault(c=>c.Id==phone.Id);}
            catch(Exception ex){MessageBox.Show(dialog,ex.Message);}
        };
        dialog.Content=panel;dialog.ShowDialog();
    }
    private void CategorizePhone(object sender,RoutedEventArgs e)
    {
        if(service is null||Phones.SelectedItem is not ChatEntry phone||phone.IsGroup||phone.Id==PhoneDirectory.LegacyId)return;
        var values=PromptFields("设置分组（同名归入同一组）","分组名称（留空为未分组）");
        if(values==null)return;
        try{service.Phones.Categorize(phone.Id,values[0]);RefreshPhones();}catch(Exception error){StatusText.Text=error.Message;}
    }
    private void CreateGroup(object sender,RoutedEventArgs e)=>EditGroup(null);
    private void ManageGroup(object sender,RoutedEventArgs e)
    {
        if(service is null||Phones.SelectedItem is not ChatEntry {IsGroup:true} entry)return;
        EditGroup(service.Groups.Find(entry.Id[6..]));
    }
    private void EditGroup(GroupDirectory.Group? group)
    {
        if(service is null)return;
        var devices=service.Phones.List().Where(p=>p.Id!=PhoneDirectory.LegacyId&&(!p.Archived||group?.Members.Contains(p.Id)==true)).ToArray();
        if(devices.Length==0){MessageBox.Show(this,"请先扫码添加手机。");return;}
        var dialog=new Window{Title=group==null?"创建群聊":"管理群聊",Owner=this,Width=400,Height=460,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var panel=new DockPanel{Margin=new Thickness(15)};
        var top=new StackPanel();DockPanel.SetDock(top,Dock.Top);panel.Children.Add(top);
        top.Children.Add(new TextBlock{Text="群名称"});var name=new TextBox{Text=group?.Name??"",MaxLength=60,Padding=new Thickness(8),Margin=new Thickness(0,5,0,10)};top.Children.Add(name);
        top.Children.Add(new TextBlock{Text="成员可共享群内全部历史和文件；移出后不能再从电脑下载。",TextWrapping=TextWrapping.Wrap,Foreground=Brushes.DarkSlateGray,Margin=new Thickness(0,0,0,10)});
        var footer=new StackPanel();DockPanel.SetDock(footer,Dock.Bottom);panel.Children.Add(footer);
        var save=new Button{Content="保存群聊",IsDefault=true,Margin=new Thickness(0,8,0,0)};footer.Children.Add(save);
        var scroll=new ScrollViewer{VerticalScrollBarVisibility=ScrollBarVisibility.Auto};var members=new StackPanel();scroll.Content=members;panel.Children.Add(scroll);
        var checks=devices.Select(p=>new CheckBox{Content=p.Display,Tag=p.Id,IsChecked=group?.Members.Contains(p.Id)==true,Margin=new Thickness(5,7,5,7)}).ToArray();
        foreach(var check in checks)members.Children.Add(check);
        save.Click+=(_,_)=>{
            try{var result=service.Groups.Save(group?.Id,name.Text,checks.Where(c=>c.IsChecked==true).Select(c=>(string)c.Tag));
                dialog.DialogResult=true;phoneSignature="";RefreshPhones();Phones.SelectedItem=Phones.Items.Cast<ChatEntry>().FirstOrDefault(c=>c.Id=="group:"+result.Id);}
            catch(Exception ex){MessageBox.Show(dialog,ex.Message);}
        };
        if(group!=null){var remove=new Button{Content="解散群聊",Margin=new Thickness(0,8,0,0)};footer.Children.Add(remove);remove.Click+=(_,_)=>{
            if(MessageBox.Show(dialog,"解散后所有手机不能再访问群聊。电脑文件保留。","解散群聊",MessageBoxButton.YesNo)==MessageBoxResult.Yes){service.Groups.Remove(group.Id);dialog.DialogResult=true;RefreshPhones();}
        };}
        dialog.Content=panel;dialog.ShowDialog();
    }
    private void RefreshHistory()
    {
        var store=CurrentStore;
        if (store is null) { rows.Clear(); return; }
        // Preserve existing row controls so newly arriving messages do not
        // destroy text selection/focus. Display chronologically like a chat.
        // Follow only real new rows, even if the user is reading older messages.
        // The transfer store also notifies on progress/receipt/preview updates;
        // these must never repeatedly jump the scroll position.
        bool follow = false;
        var latest = store.DisplayList().OrderBy(x => x.Item.Time)
            .ThenBy(x => x.Item.Id).ToArray();
        var ids = latest.Select(x => x.Item.Id).ToHashSet();
        for (int i = rows.Count - 1; i >= 0; i--)
            if (!ids.Contains(rows[i].Item.Id)) rows.RemoveAt(i);
        var known = rows.Select(x => x.Item.Id).ToHashSet();
        for (int i = 0; i < latest.Length; i++)
        {
            var next=latest[i];
            if (known.Add(next.Item.Id)) {rows.Insert(i, MakeRow(store,next.Item,next.Progress,next.Pending));follow=true;}
            else if (i < rows.Count && rows[i].Item.Id == next.Item.Id)
            {
                var old=rows[i];
                if(old.Item.PreviewSha256!=next.Item.PreviewSha256 || old.IsPending!=next.Pending || old.Item!=next.Item)
                    rows[i]=MakeRow(store,next.Item,next.Progress,next.Pending);
                else old.UpdateProgress(next.Progress);
            }
        }
        if (follow && rows.Count > 0) QueueFollowLatest(store);
    }
    private void QueueFollowLatest(TransferStore store)
    {
        var generation=++historyScrollGeneration;
        Dispatcher.BeginInvoke(new Action(()=>{
            // A queued layout pass for another conversation cannot move this one.
            if(closing||generation!=historyScrollGeneration||!ReferenceEquals(CurrentStore,store)||rows.Count==0)return;
            History.ScrollIntoView(rows[^1]);History.UpdateLayout();
            FindDescendant<ScrollViewer>(History)?.ScrollToEnd();
        }),System.Windows.Threading.DispatcherPriority.Loaded);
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
        ActivateRemote.Visibility = service.RelayActivated && service.FreeRelayOnline ? Visibility.Collapsed : Visibility.Visible;
        MeshHint.Text = service.FreeRelayOnline ? "免费中转 · 异地互传在线"
            : service.RelayConfigured ? "免费中转正在连接或重试；局域网不受影响。" : "免费中转尚未激活。";
        CustomRelayHint.Text=service.CustomRelayEndpoint is null?"自建中转：未配置":
            $"自建中转：{(service.CustomRelayOnline?"在线":"正在连接或重试")} · {service.CustomRelayEndpoint.Host} · {service.OfflineStatus}（仅私聊）";
    }
    private async void ConfigureCustomRelay(object sender,RoutedEventArgs args)
    {
        if(service is null||!ready||closing)return;
        var dialog=new Window{Title="我的中转服务器",Owner=this,Width=460,SizeToContent=SizeToContent.Height,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,Background=Brushes.White};
        var panel=new StackPanel{Margin=new Thickness(18)};
        panel.Children.Add(new TextBlock{Text="配置已部署的自建 LinkBridge 中转服务。免费中转仍可使用；新版自建服务器支持私聊云端离线暂存，需重新激活一次并让手机连接。群聊暂不支持云端暂存。",TextWrapping=TextWrapping.Wrap});
        var endpoint=new TextBox{Text=service.CustomRelayEndpoint?.AbsoluteUri??"",Margin=new Thickness(0,10,0,4),Padding=new Thickness(8)};
        panel.Children.Add(new TextBlock{Text="服务器 WSS 地址（例如 wss://relay.example.com）",Margin=new Thickness(0,8,0,0)});
        panel.Children.Add(endpoint);
        panel.Children.Add(new TextBlock{Text="自建服务器的激活码（仅配置时使用）",Margin=new Thickness(0,8,0,0)});
        var code=new PasswordBox{Margin=new Thickness(0,4,0,10),Padding=new Thickness(8)};panel.Children.Add(code);
        var row=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var disable=new Button{Content="停用自建",Margin=new Thickness(4),IsEnabled=service.CustomRelayEndpoint is not null};
        var cancel=new Button{Content="取消",IsCancel=true,Margin=new Thickness(4)};
        var save=new Button{Content="激活并保存",IsDefault=true,Margin=new Thickness(4)};
        var removing=false;
        disable.Click+=(_,_)=>{removing=true;dialog.DialogResult=true;};
        save.Click+=(_,_)=>dialog.DialogResult=true;row.Children.Add(disable);row.Children.Add(cancel);row.Children.Add(save);panel.Children.Add(row);
        dialog.Content=panel;
        if(dialog.ShowDialog()!=true)return;
        var secret=code.Password;code.Clear();
        if(sender is Button b)b.IsEnabled=false;
        try{
            if(removing){await service.DisableCustomRelayAsync();StatusText.Text="已停用自建中转，免费中转不受影响";}
            else{await service.ActivateCustomRelayAsync(LinkService.ParseCustomRelay(endpoint.Text),secret,stopping.Token);StatusText.Text=service.OfflineEnabled?"自建服务器及云端离线暂存已激活":"自建服务器已激活；该服务器尚不支持云端暂存";}
        }catch(Exception){StatusText.Text="配置自建中转失败，请检查 WSS 地址、证书和激活码。";}
        finally{if(sender is Button button)button.IsEnabled=true;UpdateRemoteHint();}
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
        try { if (service is null) return; RequireStore().AddText(MessageInput.Text, "pc"); MessageInput.Clear(); }
        catch (Exception e) { MessageBox.Show(e.Message); }
    }
    private Row MakeRow(TransferStore store,TransferItem item, TransferProgress? progress=null, bool pending=false)
    {
        BitmapSource? image = null;
        if (!pending && item.Kind=="file") {
            if (item.PreviewSha256 is not null) image=MediaPreviewService.ReadImage(store.PreviewPath(item));
            else if (TransferStore.MediaKind(item.Name)=="image") image=MediaPreviewService.ReadImage(store.FilePath(item));
        }
        return new Row(store,item,image,progress,pending);
    }
    private async Task AddFile(string sourcePath,string name,TransferStore target)
    {
        await using var source=File.OpenRead(sourcePath);StatusText.Text="正在准备文件…";
        var item=await target.AddFileAsync(name,source,"pc",source.Length,null,stopping.Token);
        StatusText.Text="文件已准备";
        try {var preview=await MediaPreviewService.CreateAsync(sourcePath,name);if(preview.HasValue)target.SetPreview(item.Id,preview.Value.Bytes,preview.Value.Duration);}
        catch { /* Original data remains available. */ }
    }
    private void RenamePhone(object sender,RoutedEventArgs args)
    {
        if(service is null||Phones.SelectedItem is not ChatEntry phone||phone.IsGroup||phone.Id==PhoneDirectory.LegacyId)return;
        var dialog=new Window{Title="手机备注",Owner=this,Width=380,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var panel=new StackPanel{Margin=new Thickness(16)};
        var input=new TextBox{Text=phone.Name,MaxLength=60,Padding=new Thickness(8)};
        var save=new Button{Content="保存备注",IsDefault=true,Margin=new Thickness(0,10,0,0)};
        save.Click+=(_,_)=>dialog.DialogResult=true;panel.Children.Add(input);panel.Children.Add(save);dialog.Content=panel;
        if(dialog.ShowDialog()!=true)return;
        try{service.Phones.Rename(phone.Id,input.Text);RefreshPhones();}catch(Exception e){StatusText.Text=e.Message;}
    }
    private async void SendGroup(object sender,RoutedEventArgs args)
    {
        if(service is null)return;
        var phones=service.Phones.Visible().Where(p=>p.Id!=PhoneDirectory.LegacyId).ToArray();
        if(phones.Length==0){MessageBox.Show(this,"请先用新版手机客户端扫码连接。");return;}
        var dialog=new Window{Title="选择群发手机",Owner=this,Width=430,Height=490,WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=Brushes.White};
        var panel=new DockPanel{Margin=new Thickness(16)};
        var footer=new StackPanel();
        DockPanel.SetDock(footer,Dock.Bottom);panel.Children.Add(footer);
        var text=new TextBox{AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=75,Margin=new Thickness(0,8,0,8)};
        footer.Children.Add(new TextBlock{Text="群发文字（可留空，选择文件）"});footer.Children.Add(text);
        string[] paths=[];
        var pick=new Button{Content="选择文件",Padding=new Thickness(8),Margin=new Thickness(0,0,0,8)};
        pick.Click+=(_,_)=>{var d=new OpenFileDialog{Multiselect=true,Filter="所有文件|*.*"};if(d.ShowDialog(dialog)==true){paths=d.FileNames;pick.Content=$"已选 {paths.Length} 个文件";}};
        footer.Children.Add(pick);
        var send=new Button{Content="发送给选中手机",Padding=new Thickness(10),IsDefault=true};footer.Children.Add(send);
        var list=new ListBox{ItemsSource=phones,SelectionMode=SelectionMode.Multiple,DisplayMemberPath="Display"};panel.Children.Add(list);
        send.Click+=(_,_)=>{if(list.SelectedItems.Count==0||(string.IsNullOrWhiteSpace(text.Text)&&paths.Length==0)){MessageBox.Show(dialog,"请选择接收手机，并输入文字或选择文件。");return;}dialog.DialogResult=true;};
        dialog.Content=panel;
        if(dialog.ShowDialog()!=true)return;
        var targets=list.SelectedItems.Cast<PhoneDirectory.Phone>().ToArray();
        var message=text.Text;
        try{
            if(message.Length>65536)throw new ArgumentException("文字不能超过 65536 字符");
            var targetIds=targets.Select(t=>t.Id).ToArray();
            var directory=service.Phones;
            if(!string.IsNullOrWhiteSpace(message))directory.SendText(targetIds,message);
            int sent=0,failed=0;
            foreach(var path in paths){
                var result=await directory.SendFilesAsync(targetIds,path,Path.GetFileName(path),stopping.Token,async (store,item)=>{
                    try{var preview=await MediaPreviewService.CreateAsync(path,item.Name);if(preview.HasValue)store.SetPreview(item.Id,preview.Value.Bytes,preview.Value.Duration);}
                    catch{/* Original verified file remains available. */}
                });
                sent+=result.Sent;failed+=result.Failed;
            }
            StatusText.Text=$"已为 {targets.Length} 台手机准备发送"+(paths.Length>0?$" · 文件 {sent} 份成功，{failed} 份失败":"");
        }catch(Exception e){StatusText.Text="群发失败："+e.GetBaseException().Message;}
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
        if(CurrentStore is null){MessageBox.Show(this,"请选择接收文件的手机后再分享。");return;}
        if(MessageBox.Show(this,$"将这 {files.Length} 个文件发送给 {ChatTitle.Text}？","来自 Windows 文件分享",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        await SendDroppedFiles(files);
    }
    private async void OnChatPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if(args.Key!=Key.V || Keyboard.Modifiers!=ModifierKeys.Control)return;
        try
        {
            var clipboard=Clipboard.GetDataObject();
            if(!ClipboardAttachmentService.HasAttachments(clipboard))return; // Leave ordinary text paste untouched.
            args.Handled=true;
            await PasteAttachmentsAsync(clipboard!);
        }
        catch(Exception error){StatusText.Text="无法粘贴附件："+error.GetBaseException().Message;}
    }
    private async void OnMessagePasting(object sender, DataObjectPastingEventArgs args)
    {
        if(!ClipboardAttachmentService.HasAttachments(args.SourceDataObject))return;
        args.CancelCommand();
        try{await PasteAttachmentsAsync(args.SourceDataObject);}
        catch(Exception error){StatusText.Text="无法粘贴附件："+error.GetBaseException().Message;}
    }
    private async Task PasteAttachmentsAsync(IDataObject clipboard, Func<Window, string, ClipboardAttachmentService, bool>? confirm=null)
    {
        if(pastingAttachments||closing)return;
        var selected=phoneId;
        var ownerService=service;
        var target=CurrentStore;
        var targetName=ChatTitle.Text;
        if(!ready||ownerService is null||selected is null||target is null){StatusText.Text="请先选择接收附件的手机或群聊";return;}
        pastingAttachments=true;
        try
        {
            using var batch=ClipboardAttachmentService.Capture(clipboard);
            if(batch is null)return;
            if(batch.Entries.Count==0){StatusText.Text="剪贴板中没有可发送的文件（不支持文件夹或超限文件）";return;}
            bool accepted=confirm?.Invoke(this,targetName,batch)??(new PasteConfirmationWindow(this,targetName,batch).ShowDialog()==true);
            if(!accepted)return;
            // Confirmation and sending are both bound to the original recipient.
            // A nested modal event must not cause a file to be sent to a different chat.
            var stillExists=selected.StartsWith("group:")?ownerService.Groups.Find(selected[6..])?.Store:ownerService.Phones.Find(selected);
            if(closing||!ReferenceEquals(service,ownerService)||!ReferenceEquals(stillExists,target))
            {StatusText.Text="原接收会话已不存在，附件未发送";return;}
            int done=0,failed=0;
            foreach(var entry in batch.Entries)
            {
                if(stopping.IsCancellationRequested)break;
                try { await AddFile(entry.Path,entry.Name,target);done++; }
                catch(Exception) when(!stopping.IsCancellationRequested){failed++;}
            }
            if(!closing)StatusText.Text=$"粘贴发送：{done} 个文件已准备，{failed} 个失败";
        }
        finally{pastingAttachments=false;}
    }
    private async Task VerifyAttachmentUiAsync(string directory, LinkService fixture, TransferStore target)
    {
        // Actual WPF entry test uses an isolated IDataObject rather than replacing
        // the logged-in Windows user's clipboard.
        var file=Path.Combine(directory,"粘贴测试.txt");
        File.WriteAllText(file,"clipboard content");
        var data=new DataObject(DataFormats.FileDrop,new[]{file});
        var plain=new DataObject(DataFormats.UnicodeText,"普通文本");
        if(ClipboardAttachmentService.HasAttachments(plain)||ClipboardAttachmentService.Capture(plain) is not null)
            throw new InvalidOperationException("Normal text paste was captured");
        var before=target.List().Length;
        bool ConfirmWithRealDialog(Window owner,string recipient,ClipboardAttachmentService batch,bool send)
        {
            if(batch.Entries.Count!=1 || batch.Entries[0].Size!=new FileInfo(file).Length || !recipient.Contains("启动测试群"))
                throw new InvalidOperationException("Paste confirmation contents incorrect");
            var dialog=new PasteConfirmationWindow(owner,recipient,batch);
            dialog.Loaded+=(_,_)=>dialog.Dispatcher.BeginInvoke(new Action(()=>
                ((Button)dialog.FindName(send?"ConfirmButton":"CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            return dialog.ShowDialog()==true;
        }
        await PasteAttachmentsAsync(data,(owner,recipient,batch)=>ConfirmWithRealDialog(owner,recipient,batch,false));
        if(target.List().Length!=before)throw new InvalidOperationException("Cancelled paste sent a file");
        var other=fixture.Phones.List().First();
        var otherBefore=other.Store.List().Length;
        await PasteAttachmentsAsync(data,(owner,recipient,batch)=>{
            var accepted=ConfirmWithRealDialog(owner,recipient,batch,true);
            Phones.SelectedItem=Phones.Items.Cast<ChatEntry>().Single(x=>x.Id==other.Id);
            return accepted;
        });
        if(target.List().Length!=before+1 || other.Store.List().Length!=otherBefore ||
            !target.List().Any(x=>x.Name==Path.GetFileName(file)&&File.ReadAllText(target.FilePath(x))=="clipboard content"))
            throw new InvalidOperationException("Confirmed paste target or content incorrect");

        // A colored screenshot with the actual problem pattern: zero-filled
        // reserved alpha but distinct nonzero RGB across the entire image.
        byte[] pixels=new byte[2000*100*4];
        for(int y=0;y<100;y++)for(int x=0;x<2000;x++)
        {
            int pos=(y*2000+x)*4;
            pixels[pos]=(byte)(x<1000?20:210);
            pixels[pos+1]=(byte)(y<50?40:180);
            pixels[pos+2]=(byte)(x<1000?230:35);
        }
        var bitmap=BitmapSource.Create(2000,100,96,96,PixelFormats.Bgra32,null,pixels,2000*4);
        bitmap.Freeze();
        var imageData=new DataObject(DataFormats.Bitmap,bitmap);
        static byte[] Pixel(BitmapSource image,int x,int y)
        {
            var rgba=new FormatConvertedBitmap(image,PixelFormats.Bgra32,null,0);
            byte[] result=new byte[4];rgba.CopyPixels(new Int32Rect(x,y,1,1),result,4,0);return result;
        }
        void CheckColor(BitmapSource image,int x,int y,byte[] expected,int tolerance=0)
        {
            var actual=Pixel(image,x,y);
            if(actual.Zip(expected,(a,b)=>Math.Abs(a-b)).Any(x=>x>tolerance))
                throw new InvalidOperationException($"Clipboard pixel mismatch {x},{y}: [{string.Join(",",actual)}]");
        }
        // Send to the selected chat via the exact paste handler and real modal.
        Phones.SelectedItem=Phones.Items.Cast<ChatEntry>().Single(x=>x.Id.StartsWith("group:")&&x.Name.Contains("启动测试群"));
        string? temp=null;
        string? name=null;
        bool ConfirmImage(Window owner,string recipient,ClipboardAttachmentService batch,bool send)
        {
            var entry=batch.Entries.Single();temp=entry.Path;name=entry.Name;
            CheckColor(ImageDecodeService.Read(temp).Bitmap,0,0,[20,40,230,255]);
            CheckColor(ImageDecodeService.Read(temp).Bitmap,1999,99,[210,180,35,255]);
            var dialog=new PasteConfirmationWindow(owner,recipient,batch);
            dialog.Loaded+=(_,_)=>dialog.Dispatcher.BeginInvoke(new Action(()=>
                ((Button)dialog.FindName(send?"ConfirmButton":"CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            return dialog.ShowDialog()==true;
        }
        before=target.List().Length;
        await PasteAttachmentsAsync(imageData,(owner,recipient,batch)=>ConfirmImage(owner,recipient,batch,false));
        if(temp is null||File.Exists(temp)||target.List().Length!=before)throw new InvalidOperationException("Cancelled image paste leaked or sent a file");
        await PasteAttachmentsAsync(imageData,(owner,recipient,batch)=>ConfirmImage(owner,recipient,batch,true));
        if(temp is null||File.Exists(temp)||target.List().Length!=before+1)throw new InvalidOperationException("Confirmed image paste leaked or was not sent");
        var first=target.List().Single(x=>x.Name==name);
        CheckColor(ImageDecodeService.Read(target.FilePath(first)).Bitmap,0,0,[20,40,230,255]);
        CheckColor(ImageDecodeService.Read(target.FilePath(first)).Bitmap,1999,99,[210,180,35,255]);
        var preview=MediaPreviewService.ReadImage(target.PreviewPath(first))??throw new InvalidOperationException("Missing thumbnail");
        CheckColor(preview,8,2,[20,40,230,255],35);
        CheckColor(preview,preview.PixelWidth-9,preview.PixelHeight-3,[210,180,35,255],35);

        // Native exact PNG must win even when a zero-alpha Bitmap is also
        // advertised. This real transparent PNG is never made opaque.
        var transparent=BitmapSource.Create(96,96,96,96,PixelFormats.Bgra32,null,
            Enumerable.Range(0,96*96).SelectMany(i=>i%96<48?new byte[]{0,0,0,0}:new byte[]{45,180,230,255}).ToArray(),96*4);
        byte[] png;
        using(var mem=new MemoryStream())
        {
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(transparent));encoder.Save(mem);png=mem.ToArray();
        }
        var native=new DataObject();
        native.SetData("PNG",png,false);
        native.SetData(DataFormats.Bitmap,bitmap);
        using(var batch=ClipboardAttachmentService.Capture(native)??throw new InvalidOperationException("Native PNG clipboard missing"))
        {
            var entry=batch.Entries.Single();
            if(!File.ReadAllBytes(entry.Path).SequenceEqual(png))throw new InvalidOperationException("Native PNG changed");
            CheckColor(ImageDecodeService.Read(entry.Path).Bitmap,0,0,[0,0,0,0]);
            var jpeg=await MediaPreviewService.CreateAsync(entry.Path,entry.Name)??throw new InvalidOperationException("Missing transparent PNG preview");
            using var stream=new MemoryStream(jpeg.Bytes);
            var decoded=BitmapFrame.Create(stream,BitmapCreateOptions.None,BitmapCacheOption.OnLoad);
            CheckColor(decoded,8,8,[255,255,255,255],15);
            CheckColor(decoded,88,88,[45,180,230,255],35);
        }
        using(var pngStream=new MemoryStream(png,false))
        {
            pngStream.Position=7;
            var pngOnly=new DataObject();pngOnly.SetData("PNG",pngStream,false);
            if(!ClipboardAttachmentService.HasAttachments(pngOnly))throw new InvalidOperationException("PNG-only clipboard not recognized");
            using var batch=ClipboardAttachmentService.Capture(pngOnly)??throw new InvalidOperationException("PNG stream clipboard not captured");
            if(!File.ReadAllBytes(batch.Entries.Single().Path).SequenceEqual(png)||pngStream.Position!=7)
                throw new InvalidOperationException("Native PNG stream changed");
        }
        // Even a fully transparent PNG is legitimate; don't infer screenshot
        // opacity from source PNG bytes. The all-zero-alpha heuristic applies
        // only when WPF supplies a bitmap without explicit transparency metadata.
        byte[] invisiblePng;
        using(var mem=new MemoryStream())
        {
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));encoder.Save(mem);invisiblePng=mem.ToArray();
        }
        var fullyTransparent=new DataObject();fullyTransparent.SetData("PNG",invisiblePng,false);
        using(var batch=ClipboardAttachmentService.Capture(fullyTransparent)!)
        {
            var entry=batch.Entries.Single();
            if(!File.ReadAllBytes(entry.Path).SequenceEqual(invisiblePng)||
                Pixel(ImageDecodeService.Read(entry.Path).Bitmap,0,0)[3]!=0)
                throw new InvalidOperationException("Fully transparent PNG was incorrectly repaired");
        }
        var malformed=new DataObject();malformed.SetData("PNG",new byte[]{1,2,3},false);malformed.SetData(DataFormats.Bitmap,bitmap);
        using(var batch=ClipboardAttachmentService.Capture(malformed)!)
            CheckColor(ImageDecodeService.Read(batch.Entries.Single().Path).Bitmap,1999,99,[210,180,35,255]);
        // Direct 24-bit color and raw DIB bottom-up with padding both preserve
        // distinct corner colors; portable tests cover bitfields/top-down.
        byte[] bgr=[10,20,230, 220,30,40, 50,210,60, 90,80,70, 180,50,20, 60,70,240];
        var bgrImage=BitmapSource.Create(3,2,96,96,PixelFormats.Bgr24,null,bgr,9);
        using(var batch=ClipboardAttachmentService.Capture(new DataObject(DataFormats.Bitmap,bgrImage))!)
        {
            var decoded=ImageDecodeService.Read(batch.Entries.Single().Path).Bitmap;
            CheckColor(decoded,0,0,[10,20,230,255]);CheckColor(decoded,2,1,[60,70,240,255]);
        }
        byte[] dib=new byte[64];System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dib,40);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4),3);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8),2);
        dib[12]=1;dib[14]=24;bgr.AsSpan(9,9).CopyTo(dib.AsSpan(40));bgr.AsSpan(0,9).CopyTo(dib.AsSpan(52));
        var dibData=new DataObject();dibData.SetData(DataFormats.Dib,dib,false);
        using(var batch=ClipboardAttachmentService.Capture(dibData)!)
        {
            var decoded=ImageDecodeService.Read(batch.Entries.Single().Path).Bitmap;
            CheckColor(decoded,0,0,[10,20,230,255]);CheckColor(decoded,2,1,[60,70,240,255]);
        }
        TransferItem second;
        using(var image=File.OpenRead(target.FilePath(first)))
            second=await target.AddFileAsync("第二张.png",image,"pc",image.Length,null,CancellationToken.None);
        var viewer=new ImageViewerWindow(this,[new(target,first),new(target,second)],first.Id);
        viewer.Show();
        try
        {
            await Dispatcher.InvokeAsync(()=>viewer.UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await viewer.VerifyViewerAsync();
        }
        finally{viewer.Close();}
    }
    private void OnFileDragOver(object sender, DragEventArgs args)
    {
        if (!args.Data.GetDataPresent(DataFormats.FileDrop)) return;
        args.Effects = ready && CurrentStore is not null ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }
    private async void OnFileDrop(object sender, DragEventArgs args)
    {
        if (!args.Data.GetDataPresent(DataFormats.FileDrop)) return;
        args.Handled = true;
        if (!ready || CurrentStore is null || args.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        await SendDroppedFiles(paths);
    }
    private async Task SendDroppedFiles(string[] paths)
    {
        var target=RequireStore();
        try {
            var files = paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (files.Length == 0) { StatusText.Text = "请拖入文件（不支持文件夹）"; return; }
            int done=0, failed=0;
            foreach (var path in files)
            {
                try { await AddFile(path, Path.GetFileName(path),target); done++; }
                catch (Exception) { failed++; }
            }
            StatusText.Text = $"拖拽发送：{done} 个文件已准备，{failed} 个失败";
        } catch(Exception e){StatusText.Text=e.GetBaseException().Message;}
    }
    private void DeleteRecord(object sender, RoutedEventArgs args)
    {
        if (service is null || sender is not FrameworkElement { DataContext: Row row } || row.IsPending) return;
        if (MessageBox.Show(this,"手机和当前电脑的这条聊天记录将同步删除，原文件和另存文件保留。"+(service.OfflineEnabled?" 已上传云端的待接收记录不能撤回。":""),"删除记录",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes) return;
        try { row.Store.DeleteRecord(row.Item.Id); favorites.Remove(row.Item.Id); PersistFavorites(); RefreshHistory(); }
        catch(Exception e) { StatusText.Text=e.GetBaseException().Message; }
    }
    private void ClearRecords(object sender, RoutedEventArgs args)
    {
        if (service is null||CurrentStore is null) return;
        var store=RequireStore();
        if (MessageBox.Show(this,"确定清空当前会话的全部记录？手机同步更新，原文件和另存文件保留。"+(service.OfflineEnabled?" 已上传云端的待接收记录不能撤回。":""),"清空记录",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes) return;
        try { var ids=store.List().Select(x=>x.Id).ToArray();var count=store.ClearRecords();foreach(var id in ids)favorites.Remove(id);PersistFavorites();RefreshHistory();StatusText.Text=$"已清空 {count} 条记录"; }
        catch(Exception e) { StatusText.Text=e.GetBaseException().Message; }
    }
    private void PersistFavorites()
    {
        if(service is not null)File.WriteAllLines(Path.Combine(service.Store.DirectoryPath,"favorites.txt"),favorites);
    }
    private async Task PickFiles(string filter, bool camera=false)
    {
        if(service is null)return;
        var target=RequireStore();
        var dialog=new OpenFileDialog{Filter=filter,Multiselect=true};
        if(camera){var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),"Camera Roll");if(Directory.Exists(path))dialog.InitialDirectory=path;}
        if(dialog.ShowDialog()!=true)return;
        try{foreach(var path in dialog.FileNames)await AddFile(path,Path.GetFileName(path),target);}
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
        await using var input=new MemoryStream(bytes);await RequireStore().AddFileAsync(name,input,"pc",bytes.Length,null,stopping.Token);
    }
    private async void AttachmentAction(object sender,RoutedEventArgs args)
    {
        AttachmentPanel.Visibility=Visibility.Collapsed;
        if(service is null||sender is not FrameworkElement{Tag:string kind})return;
        if(CurrentStore is null){StatusText.Text="请先选择手机";return;}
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
                    dlg.Content=stack;if(dlg.ShowDialog()==true&&box.SelectedItem is Row row){if(row.IsFile)await AddFile(row.Store.FilePath(row.Item),row.Item.Name,RequireStore());else RequireStore().AddText(row.Item.Text,"pc");}break;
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
            var item=row.Item;var path=row.Store.FilePath(item);var kind=TransferStore.MediaKind(item.Name);
            if(kind=="image"){
                var images=row.Store.List().Where(x=>x.Kind=="file"&&TransferStore.MediaKind(x.Name)=="image")
                    .OrderBy(x=>x.Time).ThenBy(x=>x.Id)
                    .Select(x=>new ImageViewerWindow.Entry(row.Store,x)).ToArray();
                new ImageViewerWindow(this,images,item.Id).ShowDialog();return;
            }
            if(kind is "video" or "audio"){await MediaPreviewService.ShowAsync(this,path,item);return;}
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
            var path=await row.Store.RevealNamedFileAsync(row.Item.Id,stopping.Token);
            var explorer=new System.Diagnostics.ProcessStartInfo("explorer.exe"){UseShellExecute=true};
            explorer.Arguments="/select,\""+path+"\"";
            System.Diagnostics.Process.Start(explorer);
        }catch(Exception e){StatusText.Text="无法打开文件位置："+e.GetBaseException().Message;}
    }
    private void SaveFile(object sender, RoutedEventArgs args)
    {
        if (service is null || sender is not FrameworkElement { DataContext: Row row } || !row.IsFile || row.IsPending) return;
        var dialog = new SaveFileDialog { FileName = row.Item.Name }; if (dialog.ShowDialog() != true) return;
        try { File.Copy(row.Store.FilePath(row.Item), dialog.FileName, true); StatusText.Text="已保存文件"; } catch(Exception e) { MessageBox.Show(e.Message); }
    }
    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (uiSmokeMode) { remoteStatus.Stop(); HideConnectionToast(); return; }
        if (closed) return;
        args.Cancel = true;
        if (closing) return;
        closing = true;
        stopping.Cancel();
        remoteStatus.Stop();HideConnectionToast();
        try
        {
            if (service is not null) { await service.DisposeAsync(); service = null; }
            // Launch only after the listener is closed, so the new version can bind 17443.
            if (pendingUpdate is not null)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(pendingUpdate) { UseShellExecute = true });
        }
        catch (Exception e) { if (pendingUpdate is not null) MessageBox.Show(this, "新版不能自动启动。请手动运行：" + pendingUpdate + "\n" + e.Message); }
        finally { closed = true; await System.Windows.Threading.Dispatcher.Yield(); Close(); }
    }
    public sealed class Row : INotifyPropertyChanged
    {
        public Row(TransferStore store,TransferItem item, BitmapSource? preview=null, TransferProgress? progress=null, bool pending=false)
        {Store=store;Item=item;Preview=preview;State=progress;IsPending=pending;}
        public TransferStore Store {get;}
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
        public string Direction=>IsOutgoing?"电脑":Item.SenderName??"手机";
        public string Content=>IsFile?Item.Name:Item.Text;
        public string Size=>!IsFile?"":Item.Size<1024?$"{Item.Size} B":Item.Size<1048576?$"{Item.Size/1024.0:F1} KB":$"{Item.Size/1048576.0:F1} MB";
        public string Icon=>MediaKind switch{"audio"=>"♫","contact"=>"♙","location"=>"⬤","image"=>"▧","video"=>"▶",_=>"▤"};
    }
}
