using System.Buffers.Binary;
using LinkBridge.Windows;

int passed=0;
void Check(bool condition,string name)
{
    if(!condition)throw new Exception(name);
    Console.WriteLine("PASS "+name);passed++;
}
byte[] Dib(int w,int h,int bits,byte[] topDown,int header=40,uint comp=0,uint alpha=0)
{
    int height=Math.Abs(h),stride=(w*bits+31)/32*4,offset=header+(header==40&&comp!=0?(comp==6?16:12):0);
    var data=new byte[offset+height*stride];
    void W(int pos,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos),value);
    W(0,(uint)header);W(4,(uint)w);W(8,unchecked((uint)h));data[12]=1;data[14]=(byte)bits;W(16,comp);
    if(comp!=0){W(40,0xff0000);W(44,0xff00);W(48,0xff);if(header>=56||comp==6)W(52,alpha);}
    int row=w*bits/8;
    for(int y=0;y<height;y++)
        topDown.AsSpan(y*row,row).CopyTo(data.AsSpan(offset+(h<0?y:height-1-y)*stride));
    return data;
}
bool Equal(byte[] data,byte[] expected)=>ClipboardBitmapPixels.TryDecodeDib(data,out var decoded)&&decoded!.Bgra.SequenceEqual(expected);
byte[] colors=[10,20,230,220,30,40,50,210,60,90,80,70,180,50,20,60,70,240];
byte[] opaque=Enumerable.Range(0,6).SelectMany(i=>colors.AsSpan(i*3,3).ToArray().Concat(new byte[]{255})).ToArray();
Check(Equal(Dib(3,2,24,colors),opaque),"24-bit bottom-up with row padding and six distinct colors");
Check(Equal(Dib(3,-2,24,colors),opaque),"24-bit top-down with row padding");
byte[] reserved=[10,20,230,0,220,30,40,7,50,210,60,0,90,80,70,255,180,50,20,21,60,70,240,0];
Check(Equal(Dib(3,2,32,reserved),opaque),"32-bit BI_RGB reserved high byte ignored");
var zeros=reserved.ToArray();for(int i=3;i<zeros.Length;i+=4)zeros[i]=0;
Check(Equal(Dib(3,-2,32,zeros),opaque),"32-bit top-down all zero alpha screenshot");
Check(Equal(Dib(3,2,32,zeros,40,3),opaque),"32-bit BITFIELDS without alpha");
Check(Equal(Dib(3,-2,32,reserved,124,3,0xff000000),reserved),"V5 explicit alpha preserved");
Check(Equal(Dib(3,2,32,zeros,124,3,0xff000000),zeros),"V5 intentional full transparency preserved");
Check(Equal(Dib(3,2,32,reserved,40,6,0xff000000),reserved),"BI_ALPHABITFIELDS preserves alpha");
Check(!ClipboardBitmapPixels.TryDecodeDib(Dib(3,2,32,reserved)[..^1],out _),"truncated pixel data rejected");
var bad=Dib(3,2,32,reserved);BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(4),int.MaxValue);
Check(!ClipboardBitmapPixels.TryDecodeDib(bad,out _),"oversize dimensions rejected before allocating");
bad=Dib(3,2,32,reserved);BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(8),int.MinValue);
Check(!ClipboardBitmapPixels.TryDecodeDib(bad,out _),"malformed signed height rejected");
bad=Dib(3,2,32,reserved,124,3,0xff000000);BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(40),0x123456);
Check(!ClipboardBitmapPixels.TryDecodeDib(bad,out _),"noncanonical bitfields redirected to WPF fallback");
bad=Dib(3,2,32,reserved,124,3,0xff000000);BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(112),124);
Check(!ClipboardBitmapPixels.TryDecodeDib(bad,out _),"profile-bearing DIB redirected to WPF fallback");
var repair=zeros.ToArray();Check(ClipboardBitmapPixels.RepairAllZeroAlpha(repair)&&repair.SequenceEqual(opaque),"screenshot all-zero alpha repaired without changing RGB");
repair=reserved.ToArray();Check(!ClipboardBitmapPixels.RepairAllZeroAlpha(repair)&&repair.SequenceEqual(reserved),"mixed explicit alpha direct bitmap untouched");
Check(!ClipboardBitmapPixels.RepairAllZeroAlpha(new byte[3]),"partial pixels rejected");
Console.WriteLine($"{passed} checks passed");
