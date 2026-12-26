using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

/// <summary>Trusted ForgeVulkanRecord callback from forge_renderer.h.
/// The application owns the module, callback and context lifetime.</summary>
public readonly record struct VulkanEffect(nint Record, nint Context);

public enum NativePassStatus : uint { Disabled, Unsupported, Busy, Declined, Applied }

public sealed partial class FrameRenderer
{
    /// <summary>Optional post-TAA world pass before the HUD. Mutually exclusive
    /// with Dx12Effect. A successful pass must also handle spatial scaling.</summary>
    public VulkanEffect VulkanEffect { get; set; }
    /// <summary>Maximum requested fence wait for a busy Vulkan slot, in
    /// microseconds (0..8000). Zero keeps nonblocking fallback.</summary>
    public uint VulkanSlotWaitMicros { get; set; }
    /// <summary>Status of the last Present call for either native API.</summary>
    public NativePassStatus LastNativeStatus { get; private set; }

    /// <summary>Clear the effect on all views, then drain before unloading.
    /// Never wait from the recording callback itself.</summary>
    public static void DrainVulkan() => CheckWindow(forge_renderer_drain_vulkan());

    [DllImport("forge_renderer")] static extern int forge_renderer_drain_vulkan();
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_vulkan(
        WindowFrame* frame, int width, int height, ulong revision, byte* filter, int length,
        byte* foreground, Vector4* parameters, TemporalFrame* temporal, NativePass* pass);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_vulkan_wait(
        WindowFrame* frame, int width, int height, ulong revision, byte* filter, int length,
        byte* foreground, Vector4* parameters, TemporalFrame* temporal, NativePass* pass,uint waitMicros);
}
