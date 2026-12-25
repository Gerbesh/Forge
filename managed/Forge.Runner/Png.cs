using System.Buffers.Binary;
using System.IO.Compression;

namespace Forge;

// Raw offscreen output, without any UI or dependency on GDI+.
internal sealed partial class View
{
    static readonly uint[] CrcTable=Enumerable.Range(0,256).Select(i =>
    {
        uint value=(uint)i;
        for (int bit=0;bit<8;bit++) value=(value>>1)^((value&1)==0 ? 0u : 0xedb88320u);
        return value;
    }).ToArray();

    public void Png(string file)
    {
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
        BinaryPrimitives.WriteInt32BigEndian(header,Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..],Height);
        header[8]=8;
        header[9]=6;
        Chunk("IHDR"u8,header);
        using var data=new MemoryStream();
        using (var z=new ZLibStream(data,CompressionLevel.Fastest,true))
        {
            var row=new byte[1+4*Width]; // filter 0
            for (int y=0;y<Height;y++)
            {
                for (int x=0,i=y*Width*4;x<Width;x++,i+=4)
                {
                    int dst=1+x*4;
                    row[dst]=Bgra[i+2];
                    row[dst+1]=Bgra[i+1];
                    row[dst+2]=Bgra[i];
                    row[dst+3]=Bgra[i+3];
                }
                z.Write(row);
            }
        }
        Chunk("IDAT"u8,data.GetBuffer().AsSpan(0,checked((int)data.Length)));
        Chunk("IEND"u8,[]);
    }
}
