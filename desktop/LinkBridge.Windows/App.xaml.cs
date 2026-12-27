using System.IO;
using System.Windows;
using LinkBridge.Core;
namespace LinkBridge.Windows;
public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 1 && e.Args[0] == "--smoke-qr")
        {
            var dir = Path.Combine(Path.GetTempPath(), "linkbridge-qr-" + Guid.NewGuid().ToString("N"));
            int exitCode = 1;
            try
            {
                await using var service = new LinkService(dir);
                var bitmap = PairingQrService.Render(service.Pairing("192.168.0.7"));
                if (bitmap.PixelWidth < 100 || bitmap.PixelWidth != bitmap.PixelHeight || !bitmap.IsFrozen)
                    throw new InvalidDataException("QR bitmap invalid");
                exitCode = 0;
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
                Shutdown(exitCode);
            }
            return;
        }
        if(e.Args.Length==1&&e.Args[0]=="--smoke-ui")
        {
            var dir=Path.Combine(Path.GetTempPath(),"linkbridge-ui-"+Guid.NewGuid().ToString("N"));
            int exitCode=1;
            try {
                var window=new MainWindow(uiSmokeMode:true);window.Show();
                await window.VerifyUiAsync(dir);
                exitCode=0;
            } catch(Exception ex){WriteStartupError(ex);}
            finally{try{if(Directory.Exists(dir))Directory.Delete(dir,true);}catch{} Shutdown(exitCode);}
            return;
        }
        if(e.Args.Length==1&&e.Args[0]=="--smoke-shortcut")
        {
            var dir=Path.Combine(Path.GetTempPath(),"linkbridge-shortcut-"+Guid.NewGuid().ToString("N"));
            int exitCode=1;
            try { Directory.CreateDirectory(dir); await DesktopShortcutSmoke.VerifyAsync(dir); exitCode=0; }
            catch(Exception ex){WriteStartupError(ex);}
            finally{try{if(Directory.Exists(dir))Directory.Delete(dir,true);}catch{} Shutdown(exitCode);}
            return;
        }
        try
        {
            var files=ExplorerShare.Files(e.Args);
            if(files.Length>0 && await ExplorerShare.Forward(files)){Shutdown();return;}
            ExplorerShare.RefreshShortcut();
            var window=new MainWindow(files);
            window.Show();
        }
        catch(Exception ex)
        {
            var log=WriteStartupError(ex);
            MessageBox.Show("LinkBridge 启动失败："+ex.GetBaseException().Message+"\n诊断日志："+log,
                "LinkBridge 启动失败",MessageBoxButton.OK,MessageBoxImage.Error);
            Shutdown(1);
        }
    }
    private static string WriteStartupError(Exception ex)
    {
        try{
            var dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LinkBridge");
            Directory.CreateDirectory(dir);
            var file=Path.Combine(dir,"startup-error.log");
            File.WriteAllText(file,DateTimeOffset.Now.ToString("O")+"\n"+ex);
            return file;
        }catch{return "无法写入日志";}
    }
}
