using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

/// <summary>In-place operations on the premultiplied BGRA8 layer consumed by PresentScaled.</summary>
public static class HudPixels
{
    /// <summary>Composite one straight RGBA colour over the entire span.
    /// The span must contain complete pixels without row padding.</summary>
    public static void Tint(Span<byte> pixels, byte red, byte green, byte blue, byte alpha)
    {
        if ((pixels.Length & 3) != 0) throw new ArgumentException("Expected complete BGRA pixels", nameof(pixels));
        if (alpha == 0 || pixels.IsEmpty) return;
        static byte Mul(int c, int a) => (byte)((c * a + 127) / 255);
        ReadOnlySpan<byte> source = stackalloc byte[4] { Mul(blue,alpha), Mul(green,alpha), Mul(red,alpha), alpha };
        uint tint = MemoryMarshal.Read<uint>(source);
        if (alpha == 255)
        {
            MemoryMarshal.Cast<byte,uint>(pixels).Fill(tint);
            return;
        }

        // Divide by 255 with rounding. The largest product is 255 * 254.
        // Narrow before adding the premultiplied source, whose alpha and
        // every channel are bounded by alpha. The byte sum never exceeds 255.
        static Vector<ushort> Scale(Vector<ushort> value, Vector<ushort> factor)
        {
            var n = value * factor + new Vector<ushort>(128);
            return (n + (n >> 8)) >> 8;
        }
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var over = Vector.AsVectorByte(new Vector<uint>(tint));
            var factor = new Vector<ushort>((ushort)(255 - alpha));
            int width = Vector<byte>.Count;
            for (; i <= pixels.Length - width; i += width)
            {
                var chunk = pixels.Slice(i, width);
                Vector.Widen(new Vector<byte>(chunk), out var lo, out var hi);
                (over + Vector.Narrow(Scale(lo,factor), Scale(hi,factor))).CopyTo(chunk);
            }
        }
        for (; i < pixels.Length; i++)
            pixels[i] = (byte)(source[i & 3] + Mul(pixels[i], 255 - alpha));
    }
}
