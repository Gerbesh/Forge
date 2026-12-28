using System.Runtime.InteropServices;

namespace Forge;

public sealed partial class FrameRenderer
{
    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_set_material_layer(int edge, int count, int index, byte* rgba, int length);

    /// <summary>Upload a square, linear RGBA8 image to the prepared device's shared
    /// grade_layers texture array. Use grade_sampler and textureSampleGrad for repeating
    /// surfaces. Every layer has its own complete mip chain. Upload between frames.
    /// Changing the array dimensions discards all other layers. Shutdown clears them.</summary>
    public static unsafe void SetMaterialLayer(int edge, int count, int index, ReadOnlySpan<byte> rgba)
    {
        if (edge is < 1 or > 1024 || (edge & (edge - 1)) != 0 ||
            count is < 1 or > 256 || edge * edge * count > 16 * 1024 * 1024 ||
            (uint)index >= (uint)count || rgba.Length != edge * edge * 4)
            throw new ArgumentException("Expected a complete RGBA8 material layer in a power-of-two array");
        fixed (byte* bytes = rgba)
            CheckWindow(forge_renderer_set_material_layer(edge, count, index, bytes, rgba.Length));
    }
}
