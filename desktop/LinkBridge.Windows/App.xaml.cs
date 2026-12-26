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
        var files=ExplorerShare.Files(e.Args);
        if(files.Length>0 && await ExplorerShare.Forward(files)){Shutdown();return;}
        ExplorerShare.RefreshShortcut();
        var window=new MainWindow(files);
        window.Show();
    }
}
