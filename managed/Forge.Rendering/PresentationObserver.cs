using System.Runtime.InteropServices;
namespace Forge;

public enum PresentationBoundary : uint { Submitted, PresentStart, PresentEnd }

/// <summary>Trusted C ABI function (void* context, uint64_t frameId, uint32_t boundary).
/// Runs synchronously under the render lock. No exceptions or re-entry.
/// A headless frame only reports Submitted. Keep pointers live through Present.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct PresentationObserver(nint Record,nint Context,ulong FrameId);

public sealed partial class FrameRenderer
{
    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_present_marked(WindowFrame* frame,int worldWidth,int worldHeight,
        ulong revision,byte* code,int codeLength,byte* foreground,void* parameters,
        TemporalFrame* temporal,NativePass* effect,uint vulkan,uint waitMicros,Canvas* canvas,
        PresentationObserver* observer);

    /// <summary>Consumed once on entry to native presentation. Clear explicitly
    /// if a frame is cancelled or fails managed validation.</summary>
    public PresentationObserver NextPresentationObserver { get; set; }
}
