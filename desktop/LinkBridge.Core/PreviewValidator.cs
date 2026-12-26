using System.Buffers.Binary;

namespace LinkBridge.Core;

/// <summary>Reject huge/corrupt headers before any image decoder sees thumbnail bytes.</summary>
public static class PreviewValidator
{
    private static bool Valid(uint w,uint h)=>w is >0 and <=1024 && h is >0 and <=1024;
    public static bool IsBoundedImage(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length>=24 && bytes[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) &&
          bytes[12..16].SequenceEqual("IHDR"u8))
            return Valid(BinaryPrimitives.ReadUInt32BigEndian(bytes[16..20]),BinaryPrimitives.ReadUInt32BigEndian(bytes[20..24]));
        if(bytes.Length<8||bytes[0]!=0xff||bytes[1]!=0xd8)return false;
        int i=2;
        while(i+4<=bytes.Length)
        {
            if(bytes[i++]!=0xff)return false;
            while(i<bytes.Length&&bytes[i]==0xff)i++;
            if(i>=bytes.Length)return false;
            byte marker=bytes[i++];
            if(marker==0xd9||marker==0xda)return false;
            if(marker==0x01||marker is >=0xd0 and <=0xd7)continue;
            if(i+2>bytes.Length)return false;
            int length=BinaryPrimitives.ReadUInt16BigEndian(bytes[i..(i+2)]);
            if(length<2||i+length>bytes.Length)return false;
            if(marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 or 0xc5 or 0xc6 or 0xc7 or 0xc9 or 0xca or 0xcb or 0xcd or 0xce or 0xcf)
            {
                if(length<7)return false;
                return Valid(BinaryPrimitives.ReadUInt16BigEndian(bytes[(i+5)..(i+7)]),BinaryPrimitives.ReadUInt16BigEndian(bytes[(i+3)..(i+5)]));
            }
            i+=length;
        }
        return false;
    }
}
