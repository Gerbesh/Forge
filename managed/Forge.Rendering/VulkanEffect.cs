using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

/// <summary>Trusted ForgeVulkanRecord callback from forge_renderer.h.
/// The application owns the module, callback and context lifetime.</summary>
public readonly record struct VulkanEffect(nint Record, nint Context)
{
    /// <summary>Request ABI v2 to replace the temporal pass. Enable TemporalReconstruction
    /// before Submit. Use only with a ForgeVulkanReconstruction-aware recorder.</summary>
    public bool Reconstruct { get; init; }
    /// <summary>With Reconstruct, opt into ForgeVulkanReactive (v8). Its v2
    /// prefix is followed by a nullable mask view and image at scene size.</summary>
    public bool ReactiveMask { get; init; }
    /// <summary>With Reconstruct, use ABI v11 with the v8 mask and prior depth dimensions.</summary>
    public bool DynamicInput { get; init; }
    /// <summary>With Reconstruct, request ABI v12 including the v11 prefix,
    /// ray guides and unjittered RayCamera. Requires reflections or indirect light.</summary>
    public bool RayGuides { get; init; }
}

public enum NativePassStatus : uint { Disabled, Unsupported, Busy, Declined, Applied }

public sealed partial class FrameRenderer
{
    /// <summary>Optional world pass before the HUD (post-TAA by default). Mutually exclusive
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

    /// <summary>Poll only after detaching a recorder. A false result leaves
    /// the pass intact. Keep resources alive until this returns true.</summary>
    public static bool TryDrainVulkan()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        int code=forge_renderer_try_drain_vulkan();
        if (code==2) return false;
        CheckWindow(code);
        return true;
    }

    internal static bool VulkanSetupAvailable
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            try { return forge_renderer_vulkan_setup_available()!=0; }
            catch (EntryPointNotFoundException) { return false; }
        }
    }

    internal static bool VulkanGuidesAvailable
    {
        get
        {
            try { return forge_renderer_vulkan_guides()!=0; }
            catch (EntryPointNotFoundException) { return false; }
        }
    }

    [DllImport("forge_renderer")] static extern uint forge_renderer_vulkan_guides();
    [DllImport("forge_renderer")] static extern uint forge_renderer_vulkan_setup_available();
    [DllImport("forge_renderer")] static extern int forge_renderer_try_drain_vulkan();
    [DllImport("forge_renderer")] static extern int forge_renderer_drain_vulkan();
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_vulkan(
        WindowFrame* frame, int width, int height, ulong revision, byte* filter, int length,
        byte* foreground, Vector4* parameters, TemporalFrame* temporal, NativePass* pass);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_vulkan_wait(
        WindowFrame* frame, int width, int height, ulong revision, byte* filter, int length,
        byte* foreground, Vector4* parameters, TemporalFrame* temporal, NativePass* pass,uint waitMicros);
}
