using System.IO;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ComTypes=System.Runtime.InteropServices.ComTypes;
using System.Windows.Media;
using System.Windows;
using System.Windows.Media.Imaging;
using LinkBridge.Core;

namespace LinkBridge.Windows;

/// <summary>Only actual file-drop, PNG or bitmap data is captured. Text, HTML and clipboard links are left to WPF's normal paste.</summary>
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

    // PNG is a registered clipboard format; CF_DIBV5 is the native format ID 17.
    private static readonly string[] PngFormats = ["PNG", "image/png"];
    private static readonly string[] DibFormats = [DataFormats.GetDataFormat(17).Name, "DeviceIndependentBitmapV5", "DIBV5", DataFormats.Dib];
    public static bool HasAttachments(IDataObject? data) =>
        data is not null && (data.GetDataPresent(DataFormats.FileDrop, false) ||
            PngFormats.Any(f=>data.GetDataPresent(f,false)) ||
            DibFormats.Any(f=>data.GetDataPresent(f,false)) || data.GetDataPresent(DataFormats.Bitmap, true));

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
        if (!HasAttachments(data)) return null;
        var name = $"截图-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..27] + ".png";
        var temp = Path.Combine(Path.GetTempPath(), "LinkBridge-Paste-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            // Prefer native PNG bytes, not WPF's potentially lossy bitmap conversion.
            // Transparency in a genuine PNG is part of the original file.
            if (!TryWriteNativePng(data,temp))
            {
                var image=ReadDib(data)??ReadFallbackBitmap(data);
                if(image is null)throw new InvalidDataException("剪贴板图片无法读取或分辨率过大。请先保存图片，再选择文件发送。");
                var encoder=new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                encoder.Save(stream);
            }
            var size = new FileInfo(temp).Length;
            if (size > TransferStore.MaxFileBytes) throw new InvalidDataException("剪贴板图片超过文件大小限制。");
            return new([new(temp, name, size)], 0, temp);
        }
        catch { TryRemove(temp); throw; }
    }

    private static bool TryWriteNativePng(IDataObject data,string temp)
    {
        foreach(var format in PngFormats)
        {
            try
            {
                if(!data.GetDataPresent(format,false))continue;
                var raw=ReadRawFormat(data,format,TransferStore.MaxFileBytes);
                if(raw is byte[] bytes) { using var source=new MemoryStream(bytes,false); WriteBounded(source,temp); }
                else if(raw is Stream source) { WriteBounded(source,temp); }
                else continue;
                // Check header before asking WIC to decode any pixels.
                using(var stream=File.OpenRead(temp))
                {
                    Span<byte> head=stackalloc byte[24];
                    stream.ReadExactly(head);
                    if(!head[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})||
                        !head[12..16].SequenceEqual("IHDR"u8)||BinaryPrimitives.ReadUInt32BigEndian(head[8..])!=13||
                        !ClipboardBitmapPixels.ValidDimensions(BinaryPrimitives.ReadInt32BigEndian(head[16..]),BinaryPrimitives.ReadInt32BigEndian(head[20..])))
                        throw new InvalidDataException("Invalid PNG");
                    stream.Position=0;
                    var frame=BitmapFrame.Create(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
                    if(!ClipboardBitmapPixels.ValidDimensions(frame.PixelWidth,frame.PixelHeight))throw new InvalidDataException("Invalid PNG dimensions");
                    int stride=checked((frame.Format.BitsPerPixel+7)/8);
                    frame.CopyPixels(new Int32Rect(frame.PixelWidth-1,frame.PixelHeight-1,1,1),new byte[stride],stride,0);
                }
                return true;
            }
            catch(Exception e) when(IsDataError(e)){TryRemove(temp);}
        }
        return false;
    }
    private static void WriteBounded(Stream source,string temp)
    {
        long? previous=source.CanSeek?source.Position:null;
        try
        {
            if(source.CanSeek){if(source.Length>TransferStore.MaxFileBytes)throw new InvalidDataException("PNG is too large");source.Position=0;}
            using var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            byte[] buffer=new byte[81920];int n;
            while((n=source.Read(buffer,0,buffer.Length))!=0)
            {
                if(file.Length+n>TransferStore.MaxFileBytes)throw new InvalidDataException("PNG is too large");
                file.Write(buffer,0,n);
            }
        }
        finally{if(previous.HasValue)source.Position=previous.Value;}
    }
    // .NET/WPF may not expose every native bitmap/registered PNG format as a
    // managed Stream. Query the exact OLE data object already being pasted,
    // never reopen the system clipboard or read a later clipboard selection.
    private static object? ReadRawFormat(IDataObject data,string format,long maxBytes)
    {
        try
        {
            var value=data.GetData(format,false);
            if(value is byte[] or Stream)return value;
        }
        catch(Exception e) when(IsDataError(e)){}
        if(data is not ComTypes.IDataObject native)return null;
        var request=new ComTypes.FORMATETC
        {
            cfFormat=unchecked((short)DataFormats.GetDataFormat(format).Id),
            dwAspect=ComTypes.DVASPECT.DVASPECT_CONTENT,lindex=-1,ptd=IntPtr.Zero,
            tymed=ComTypes.TYMED.TYMED_HGLOBAL
        };
        if(native.QueryGetData(ref request)!=0)return null;
        native.GetData(ref request,out var medium);
        try
        {
            if(medium.tymed!=ComTypes.TYMED.TYMED_HGLOBAL||medium.unionmember==IntPtr.Zero)return null;
            ulong size=GlobalSize(medium.unionmember).ToUInt64();
            if(size==0||size>(ulong)maxBytes||size>int.MaxValue)return null;
            IntPtr ptr=GlobalLock(medium.unionmember);
            if(ptr==IntPtr.Zero)return null;
            try
            {
                var bytes=new byte[(int)size];
                Marshal.Copy(ptr,bytes,0,bytes.Length);
                return bytes;
            }
            finally{GlobalUnlock(medium.unionmember);}
        }
        finally{ReleaseStgMedium(ref medium);}
    }
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern UIntPtr GlobalSize(IntPtr memory);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll",ExactSpelling=true)] [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("ole32.dll",ExactSpelling=true)] private static extern void ReleaseStgMedium(ref ComTypes.STGMEDIUM medium);

    private static BitmapSource? ReadDib(IDataObject data)
    {
        foreach(var format in DibFormats.Distinct())
        {
            try
            {
                if(!data.GetDataPresent(format,false))continue;
                var raw=ReadRawFormat(data,format,ClipboardBitmapPixels.MaxDibBytes);
                byte[]? bytes=raw as byte[];
                if(raw is Stream stream)
                {
                    long? previous=stream.CanSeek?stream.Position:null;
                    try
                    {
                        if(stream.CanSeek){if(stream.Length>ClipboardBitmapPixels.MaxDibBytes)continue;stream.Position=0;}
                        using var copy=new MemoryStream();
                        byte[] buffer=new byte[81920];int n;
                        while((n=stream.Read(buffer,0,buffer.Length))!=0)
                        {
                            if(copy.Length+n>ClipboardBitmapPixels.MaxDibBytes)throw new InvalidDataException("DIB is too large");
                            copy.Write(buffer,0,n);
                        }
                        bytes=copy.ToArray();
                    }
                    finally{if(previous.HasValue)stream.Position=previous.Value;}
                }
                if(bytes is not null&&ClipboardBitmapPixels.TryDecodeDib(bytes,out var dib)&&dib is not null)
                    return BitmapSource.Create(dib.Width,dib.Height,96,96,PixelFormats.Bgra32,null,dib.Bgra,dib.Width*4);
            }
            catch(Exception e) when(IsDataError(e)){}
        }
        return null;
    }
    private static BitmapSource? ReadFallbackBitmap(IDataObject data)
    {
        if(!data.GetDataPresent(DataFormats.Bitmap,true)||
            data.GetData(DataFormats.Bitmap,true) is not BitmapSource image||
            !ClipboardBitmapPixels.ValidDimensions(image.PixelWidth,image.PixelHeight))return null;
        if(image.Format==PixelFormats.Bgra32||image.Format==PixelFormats.Pbgra32)
        {
            int stride=checked(image.PixelWidth*4);
            byte[] pixels=new byte[checked(stride*image.PixelHeight)];
            image.CopyPixels(pixels,stride,0);
            // Repair unspecified alpha only for fallback screenshot bitmaps.
            if(ClipboardBitmapPixels.RepairAllZeroAlpha(pixels))
                return BitmapSource.Create(image.PixelWidth,image.PixelHeight,image.DpiX,image.DpiY,PixelFormats.Bgra32,null,pixels,stride);
        }
        return image;
    }
    private static bool IsDataError(Exception e)=>e is IOException or ArgumentException or InvalidOperationException or NotSupportedException or ExternalException or FormatException;
    private static void TryRemove(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    public void Dispose() { if (temporaryImage is not null) TryRemove(temporaryImage); }
}
