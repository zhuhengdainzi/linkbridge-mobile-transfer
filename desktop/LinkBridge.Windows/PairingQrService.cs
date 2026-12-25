using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace LinkBridge.Windows;
internal static class PairingQrService
{
    public static BitmapImage Render(string pairing)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(pairing, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        using var stream = new MemoryStream(qr.GetGraphic(8));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
