using System.Runtime.InteropServices;
namespace Forge;

public enum PresentationBoundary : uint { Submitted, PresentStart, PresentEnd }

/// <summary>Trusted C ABI function (void* context, uint64_t frameId, uint32_t boundary).
/// Runs synchronously under the render lock. No exceptions or re-entry.
/// A headless frame only reports Submitted. Keep pointers live through Present.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct PresentationObserver(nint Record,nint Context,ulong FrameId);

/// <summary>CPU wall times in milliseconds, including blocking calls. Each interval
/// belongs to just one field. Generated pairs include both presents. Handoff and
/// Submit include queue submission, Native includes the external recorder.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct PresentationTiming(
    double Lock, double Setup, double Surface, double Resources, double SlotWait,
    double Handoff, double Native, double Temporal, double Compose, double Acquire,
    double Submit, double Pace, double Present);

public sealed partial class FrameRenderer
{
    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_present_marked(WindowFrame* frame,int worldWidth,int worldHeight,
        ulong revision,byte* code,int codeLength,byte* foreground,void* parameters,
        TemporalFrame* temporal,NativePass* effect,uint vulkan,uint waitMicros,Canvas* canvas,
        PresentationObserver* observer);

    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_present_profiled(WindowFrame* frame,int worldWidth,int worldHeight,
        ulong revision,byte* code,int codeLength,byte* foreground,void* parameters,
        TemporalFrame* temporal,NativePass* effect,uint vulkan,uint waitMicros,Canvas* canvas,
        PresentationObserver* observer,PresentationTiming* cost);

    [DllImport("forge_renderer")]
    static extern int forge_renderer_poll_queue_idle(out uint idle);

    /// <summary>Pump callbacks and sample the shared wgpu submission queue without
    /// requesting a GPU wait. Requires an initialized renderer. This does not
    /// indicate that the display has scanned out the last presented image.</summary>
    public static bool PollQueueIdle()
    {
        CheckWindow(forge_renderer_poll_queue_idle(out uint idle));
        return idle!=0;
    }

    [DllImport("forge_renderer")]
    static extern int forge_renderer_poll_native_slot();

    /// <summary>Check just the next DX12 or Vulkan recorder slot between frames.
    /// True if available or inactive. Does not wait for GPU work, reserve the
    /// slot, or invalidate history. Serialize with the host's presentations.</summary>
    public static bool PollNativeSlot()
    {
        int status=forge_renderer_poll_native_slot();
        if (status==2) return false;
        CheckWindow(status);
        return true;
    }

    /// <summary>Opt in to synchronous CPU phase timings without waiting for GPU queries.</summary>
    public bool ProfilePresentation { get; set; }
    public PresentationTiming? LastPresentation { get; private set; }

    unsafe int PresentObserved(WindowFrame* frame,ulong revision,byte* code,int codeLength,
        byte* foreground,void* parameters,TemporalFrame* temporal,NativePass* effect,
        uint vulkan,uint waitMicros,Canvas* canvas,PresentationObserver observer,PresentDeadline schedule)
    {
        if (NextDisplayUiQuads is { } count)
        {
            NextDisplayUiQuads=null;
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            if (vulkan!=0 || frame->Handle!=0 || motionToken==0)
                throw new InvalidOperationException("Display layers need a tracked offscreen DX12 frame.");
            if ((uint)count>(uint)frame->Count || (codeLength!=0 && count!=0))
                throw new ArgumentOutOfRangeException(nameof(NextDisplayUiQuads));
            PresentationTiming displayTiming=default;
            int status=forge_renderer_present_display(frame,Width,Height,revision,code,codeLength,
                foreground,parameters,temporal,effect,waitMicros,canvas,observer==default?null:&observer,
                ProfilePresentation?&displayTiming:null,(uint)count);
            if (status==0 && ProfilePresentation) LastPresentation=displayTiming;
            return status;
        }
        bool held=false;
        try
        {
            PresentWait wait=default;
            if (schedule.Timer is { } timer)
            {
                timer.DangerousAddRef(ref held);
                wait.Timer=timer.DangerousGetHandle();
                observer=new((nint)(delegate* unmanaged[Cdecl]<PresentWait*,ulong,uint,void>)&DelayPresent,
                    (nint)(&wait),(ulong)schedule.Timestamp);
            }
            PresentationTiming timing=default;
            int result=ProfilePresentation
                ? forge_renderer_present_profiled(frame,Width,Height,revision,code,codeLength,
                    foreground,parameters,temporal,effect,vulkan,waitMicros,canvas,observer==default?null:&observer,&timing)
                : forge_renderer_present_marked(frame,Width,Height,revision,code,codeLength,
                    foreground,parameters,temporal,effect,vulkan,waitMicros,canvas,observer==default?null:&observer);
            LastPresentDelay=wait.Elapsed;
            if (result==0 && ProfilePresentation)
            {
                // The native clock includes observer time in Present.
                double delay=Math.Min(timing.Present,wait.Elapsed.TotalMilliseconds);
                LastPresentation=timing with { Present=timing.Present-delay, Pace=timing.Pace+delay };
            }
            return result;
        }
        finally { if (held) schedule.Timer!.DangerousRelease(); }
    }

    /// <summary>Consumed once on entry to native presentation. Clear explicitly
    /// if a frame is cancelled or fails managed validation.</summary>
    public PresentationObserver NextPresentationObserver { get; set; }
}
