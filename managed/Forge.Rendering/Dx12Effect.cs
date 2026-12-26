using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

/// <summary>A trusted native callback and its context. See ForgeDx12Record in
/// forge_renderer.h. The caller owns the module and all effect resources.</summary>
public readonly record struct Dx12Effect(nint Record, nint Context)
{
    /// <summary>Request ABI v2 to replace the temporal pass. Enable TemporalReconstruction
    /// before Submit. Use only with a ForgeDx12Reconstruction-aware recorder.</summary>
    public bool Reconstruct { get; init; }
}

public enum Dx12Status : uint { Disabled, Unsupported, Busy, Declined, Applied }

public sealed partial class FrameRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    struct NativePass
    {
        public uint Size, Version;
        public nint Record, Context;
        public Dx12Status Status;
    }

    /// <summary>Optional pre-overlay pass. By default consumes TAA output when enabled,
    /// otherwise scene colour. A successful pass also handles spatial scaling.
    /// Clear the property and drain before releasing the callback or context.</summary>
    public Dx12Effect Dx12Effect { get; set; }
    /// <summary>Maximum requested wait on the oldest busy DX12 descriptor
    /// slot (0..8000 microseconds). Zero keeps nonblocking fallback.</summary>
    public uint Dx12SlotWaitMicros { get; set; }
    public Dx12Status LastDx12Status { get; private set; }

    /// <summary>Wait for in-flight native commands on the shared renderer.
    /// Only call when releasing plugin resources, never inside a callback.</summary>
    public static void DrainDx12() => CheckWindow(forge_renderer_drain_dx12());

    /// <summary>Wait for commands recorded by the current D3D12 or Vulkan effect
    /// without discarding history. Use for synchronous tool readback only, outside
    /// the callback. Still drain the appropriate backend before unloading.</summary>
    public static void WaitForNativeEffect() => CheckWindow(forge_renderer_wait_native());

    [DllImport("forge_renderer")] static extern int forge_renderer_wait_native();

    [DllImport("forge_renderer")] static extern int forge_renderer_drain_dx12();
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_dx12(
        WindowFrame* frame, int width, int height, ulong revision, byte* filter, int length,
        byte* foreground, Vector4* parameters, TemporalFrame* temporal, NativePass* pass);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_dx12_wait(
        WindowFrame* frame, int width, int height, ulong revision, byte* filter, int length,
        byte* foreground, Vector4* parameters, TemporalFrame* temporal, NativePass* pass, uint waitMicros);
}
