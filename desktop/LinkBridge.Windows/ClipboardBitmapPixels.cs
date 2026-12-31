using System.Buffers.Binary;

namespace LinkBridge.Windows;

// Packed CF_DIB/CF_DIBV5 screenshots use BGR, with row padding and often an
// undefined high byte. This helper is deliberately independent of WPF.
internal static class ClipboardBitmapPixels
{
    internal const int MaxPixels = 40_000_000;
    internal const int MaxDibBytes = MaxPixels * 4 + 4096;
    internal sealed record Dib(int Width, int Height, byte[] Bgra);
    internal static bool ValidDimensions(int width,int height) =>
        width is > 0 and <= 200_000 && height is > 0 and <= 200_000 && (long)width * height <= MaxPixels;

    internal static bool TryDecodeDib(ReadOnlySpan<byte> data,out Dib? image)
    {
        image=null;
        if(data.Length<40 || data.Length>MaxDibBytes)return false;
        int header=ReadI32(data,0);
        if(header is not (40 or 52 or 56 or 108 or 124)||header>data.Length)return false;
        int width=ReadI32(data,4),signedHeight=ReadI32(data,8);
        if(signedHeight==int.MinValue)return false;
        int height=Math.Abs(signedHeight);
        if(!ValidDimensions(width,height)||BinaryPrimitives.ReadUInt16LittleEndian(data[12..])!=1)return false;
        int bits=BinaryPrimitives.ReadUInt16LittleEndian(data[14..]);
        uint compression=ReadU32(data,16);
        if(bits is not (24 or 32)||compression is not (0 or 3 or 6)||(compression!=0&&bits!=32))return false;
        int offset=header;
        bool explicitAlpha=false;
        if(compression is 3 or 6)
        {
            if(compression==6&&header==52)return false;
            const int masks=40;
            int count=(compression==6||header>=56)?4:3;
            if(header==40)offset+=count*4;
            if(data.Length<masks+count*4)return false;
            if(ReadU32(data,masks)!=0x00ff0000||ReadU32(data,masks+4)!=0x0000ff00||ReadU32(data,masks+8)!=0x000000ff)return false;
            uint alpha=count==4?ReadU32(data,masks+12):0;
            if(alpha!=0&&alpha!=0xff000000)return false;
            if(compression==6&&alpha==0)return false;
            explicitAlpha=alpha!=0;
        }
        // Embedded ICC profiles complicate packed pixel offsets; let WPF handle
        // these less common forms rather than guessing and corrupting colors.
        if(header==124&&(ReadU32(data,112)!=0||ReadU32(data,116)!=0))return false;
        uint palette=ReadU32(data,32);
        long start=offset+(long)palette*4;
        long stride=((long)width*bits+31)/32*4;
        if(start>data.Length||stride*height>data.Length-start)return false;
        var pixels=new byte[checked(width*height*4)];
        for(int y=0;y<height;y++)
        {
            int row=checked((int)(start+(signedHeight<0?y:height-1-y)*stride));
            int dest=y*width*4;
            for(int x=0;x<width;x++,dest+=4)
            {
                int src=row+x*(bits/8);
                pixels[dest]=data[src];pixels[dest+1]=data[src+1];pixels[dest+2]=data[src+2];
                pixels[dest+3]=explicitAlpha?data[src+3]:(byte)255;
            }
        }
        image=new(width,height,pixels);
        return true;
    }

    // WPF's synthesized BGRA bitmap can inherit zero-filled reserved alpha from
    // an opaque screenshot. No RGB is discarded. Real PNG (including fully
    // transparent PNG) and explicit DIB alpha masks bypass this heuristic.
    internal static bool RepairAllZeroAlpha(Span<byte> bgra)
    {
        if(bgra.IsEmpty||bgra.Length%4!=0)return false;
        for(int i=3;i<bgra.Length;i+=4)if(bgra[i]!=0)return false;
        for(int i=3;i<bgra.Length;i+=4)bgra[i]=255;
        return true;
    }
    static int ReadI32(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
    static uint ReadU32(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}
