using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LinkBridge.Windows;

/// <summary>Loads images off the UI thread, with bounded preview dimensions and no retained file handle.</summary>
internal static class ImageDecodeService
{
    internal sealed record Decoded(BitmapSource Bitmap, int OriginalWidth, int OriginalHeight)
    {
        public bool IsReduced => Bitmap.PixelWidth != OriginalWidth || Bitmap.PixelHeight != OriginalHeight;
    }

    public static Decoded Read(string path, int maxSide = 8192, long maxPixels = 40_000_000)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 512L * 1024 * 1024) throw new InvalidDataException("图片文件过大");
        // Delay creation: inspect dimensions first, then decode only to the
        // requested size. Limit both sides, not only width (very tall images).
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
        int w = frame.PixelWidth, h = frame.PixelHeight;
        if (w <= 0 || h <= 0 || w > 200_000 || h > 200_000) throw new InvalidDataException("图片分辨率无效");
        ushort orientation = 1;
        try
        {
            if (frame.Metadata is BitmapMetadata metadata)
            {
                foreach (var q in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}" })
                {
                    try { if (metadata.GetQuery(q) is ushort value && value is >= 1 and <= 8) { orientation = value; break; } }
                    catch (Exception e) when (e is NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException) { }
                }
            }
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException) { }

        var scale = Math.Min(1d, Math.Min((double)maxSide / Math.Max(w, h), Math.Sqrt((double)maxPixels / ((long)w * h))));
        stream.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (scale < 1)
        {
            if (w >= h) image.DecodePixelWidth = Math.Max(1, (int)(w * scale));
            else image.DecodePixelHeight = Math.Max(1, (int)(h * scale));
        }
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        BitmapSource transformed = image;
        if (orientation is 2 or 4 or 5 or 7)
        {
            // EXIF 2/4/5/7 describe mirrored axes. Rotation is applied below.
            transformed = new TransformedBitmap(transformed, new ScaleTransform(-1, 1));
            transformed.Freeze();
        }
        var rotation = orientation switch { 3 or 4 => 180, 5 or 8 => 270, 6 or 7 => 90, _ => 0 };
        if (rotation != 0)
        {
            transformed = new TransformedBitmap(transformed, new RotateTransform(rotation));
            transformed.Freeze();
        }
        return orientation is >= 5 and <= 8 ? new(transformed, h, w) : new(transformed, w, h);
    }
}
