using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using LinkBridge.Core;

namespace LinkBridge.Windows;

/// <summary>Only actual file-drop or bitmap data is captured. Text, HTML and clipboard links are left to WPF's normal paste.</summary>
internal sealed class ClipboardAttachmentService : IDisposable
{
    internal sealed record Entry(string Path, string Name, long Size)
    {
        public string DisplaySize => Size < 1024 ? $"{Size} B" : Size < 1048576 ? $"{Size / 1024d:F1} KB" : $"{Size / 1048576d:F1} MB";
    }
    public IReadOnlyList<Entry> Entries { get; }
    public int Skipped { get; }
    private readonly string? temporaryImage;
    private ClipboardAttachmentService(List<Entry> entries, int skipped, string? temporaryImage = null)
    { Entries = entries.AsReadOnly(); Skipped = skipped; this.temporaryImage = temporaryImage; }

    public static bool HasAttachments(IDataObject? data) =>
        data is not null && (data.GetDataPresent(DataFormats.FileDrop, false) || data.GetDataPresent(DataFormats.Bitmap, true));

    public static ClipboardAttachmentService? Capture(IDataObject? data)
    {
        if (data is null) return null;
        if (data.GetDataPresent(DataFormats.FileDrop, false))
        {
            var entries = new List<Entry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skipped = 0;
            if (data.GetData(DataFormats.FileDrop, false) is not string[] paths)
                return new(entries, 1);
            foreach (var path in paths)
            {
                try
                {
                    // FileDrop paths must be absolute. Do not interpret pasted text as a path.
                    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) { skipped++; continue; }
                    var file = new FileInfo(path);
                    if (!seen.Add(file.FullName)) continue;
                    if (!file.Exists || file.Length > TransferStore.MaxFileBytes) { skipped++; continue; }
                    entries.Add(new(file.FullName, file.Name, file.Length));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                { skipped++; }
            }
            return new(entries, skipped);
        }
        if (!data.GetDataPresent(DataFormats.Bitmap, true)) return null;
        if (data.GetData(DataFormats.Bitmap, true) is not BitmapSource image ||
            image.PixelWidth <= 0 || image.PixelHeight <= 0 ||
            (long)image.PixelWidth * image.PixelHeight > 40_000_000)
            throw new InvalidDataException("剪贴板图片无法读取或分辨率过大。请先保存图片，再选择文件发送。");

        // Copy the rendered bitmap once into a private temporary PNG. The
        // confirmation describes exact bytes and does not depend on later clipboard contents.
        var name = $"截图-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..27] + ".png";
        var temp = Path.Combine(Path.GetTempPath(), "LinkBridge-Paste-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) encoder.Save(stream);
            var size = new FileInfo(temp).Length;
            if (size > TransferStore.MaxFileBytes) throw new InvalidDataException("剪贴板图片超过文件大小限制。");
            return new([new(temp, name, size)], 0, temp);
        }
        catch { TryRemove(temp); throw; }
    }

    private static void TryRemove(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    public void Dispose() { if (temporaryImage is not null) TryRemove(temporaryImage); }
}
