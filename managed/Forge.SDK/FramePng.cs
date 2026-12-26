using System.Buffers.Binary;
using System.IO.Compression;

namespace Forge;

public static partial class FrameArchive
{
    static readonly uint[] CrcTable=Enumerable.Range(0,256).Select(i =>
    {
        uint value=(uint)i;
        for (int bit=0;bit<8;bit++) value=(value>>1)^((value&1)==0 ? 0u : 0xedb88320u);
        return value;
    }).ToArray();

    /// <summary>Save a top-down BGRA8 image without a window or a platform image library.</summary>
    public static void WritePng(string file, int width, int height, ReadOnlySpan<byte> bgra)
    {
        if (width <= 0 || height <= 0 || checked(width * height * 4) != bgra.Length)
            throw new ArgumentException("Expected a complete BGRA8 image");
        using var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write);
        output.Write([137,80,78,71,13,10,26,10]);
        void Chunk(ReadOnlySpan<byte> tag,ReadOnlySpan<byte> data)
        {
            Span<byte> word=stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(word,data.Length);
            output.Write(word);
            output.Write(tag);
            output.Write(data);
            uint crc=uint.MaxValue;
            foreach (byte b in tag) crc=CrcTable[(crc^b)&255]^(crc>>8);
            foreach (byte b in data) crc=CrcTable[(crc^b)&255]^(crc>>8);
            BinaryPrimitives.WriteUInt32BigEndian(word,~crc);
            output.Write(word);
        }

        Span<byte> header=stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header,width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..],height);
        header[8]=8;
        header[9]=6;
        Chunk("IHDR"u8,header);
        using var data=new MemoryStream();
        using (var z=new ZLibStream(data,CompressionLevel.Fastest,true))
        {
            var row=new byte[1+4*width]; // filter 0
            for (int y=0;y<height;y++)
            {
                for (int x=0,i=y*width*4;x<width;x++,i+=4)
                {
                    int dst=1+x*4;
                    row[dst]=bgra[i+2];
                    row[dst+1]=bgra[i+1];
                    row[dst+2]=bgra[i];
                    row[dst+3]=bgra[i+3];
                }
                z.Write(row);
            }
        }
        Chunk("IDAT"u8,data.GetBuffer().AsSpan(0,checked((int)data.Length)));
        Chunk("IEND"u8,[]);
    }
}
