using Forge;
using System.Numerics;

static class HudPixelTests
{
    public static void Profile()
    {
        foreach (var (w,h) in new[] { (1920,1080), (2560,1440) })
        {
            var bytes = new byte[4*w*h];
            var samples = new double[64];
            for (int i=-12; i<samples.Length; i++)
            {
                long t = System.Diagnostics.Stopwatch.GetTimestamp();
                HudPixels.Tint(bytes, 11, 32, 52, 168);
                if (i>=0) samples[i]=System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            }
            Array.Sort(samples);
            Console.WriteLine($"HUD tint CPU {w}x{h} p50 {samples[31]:F3} ms p95 {samples[60]:F3} ms");
        }
    }

    public static void Check()
    {
        // All destination levels and opacities, unaligned start, scalar tail,
        // zero-length rows and sentinels on either side.
        var storage = new byte[4 * 259 + 2];
        var pixels = storage.AsSpan(1, storage.Length - 2);
        ReadOnlySpan<byte> rgb = [13, 118, 249];
        for (int a=0; a<=255; a++)
        {
            storage[0]=23; storage[^1]=41;
            for (int i=0; i<pixels.Length; i++) pixels[i]=(byte)(i/4);
            HudPixels.Tint(pixels, rgb[2], rgb[1], rgb[0], (byte)a);
            for (int i=0; i<pixels.Length; i++)
            {
                int channel = (i&3)==3 ? 255 : rgb[i&3];
                int expected = (channel*a+127)/255 + ((i/4%256)*(255-a)+127)/255;
                if (pixels[i]!=expected) throw new Exception($"Tint at alpha {a}, byte {i}");
            }
            if (storage[0]!=23 || storage[^1]!=41) throw new Exception("Wrote outside pixel span");
        }
        HudPixels.Tint([], 1, 2, 3, 4);
        try { HudPixels.Tint(storage, 0, 0, 0, 0); throw new Exception("Accepted partial pixel"); }
        catch (ArgumentException) { }
        for (int i=0; i<128; i++) HudPixels.Tint(pixels, 11, 32, 52, 168);
        long before=GC.GetAllocatedBytesForCurrentThread();
        for (int i=0; i<1000; i++) HudPixels.Tint(pixels, 11, 32, 52, 168);
        if (GC.GetAllocatedBytesForCurrentThread()!=before) throw new Exception("Tint allocated");
        Console.WriteLine($"HUD tint: 256 opacities, unaligned BGRA, exact rounding and zero allocations ({Vector<byte>.Count} bytes, SIMD {Vector.IsHardwareAccelerated})");
    }
}
