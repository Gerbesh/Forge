using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Forge;

public sealed partial class FrameRenderer
{
    readonly record struct PresentDeadline(SafeWaitHandle? Timer,long Timestamp);
    PresentDeadline nextPresent;

    /// <summary>Wall time spent on the last scheduled window wait. This is
    /// CPU pacing after submission, not the time when the display scanned out.</summary>
    public TimeSpan LastPresentDelay { get; private set; }

    internal bool SchedulePresent(SafeWaitHandle timer,long timestamp)
    {
        if (timestamp<=Stopwatch.GetTimestamp() || nextPresent.Timer!=null ||
            PresentIntermediates || NextPresentationObserver!=default || NextDisplayUiQuads.HasValue)
            return false;
        nextPresent=new(timer,timestamp);
        return true;
    }

    PresentDeadline TakeSchedule(nint handle)
    {
        LastPresentDelay=TimeSpan.Zero;
        var schedule=nextPresent;
        nextPresent=default;
        return handle!=0 && schedule.Timer is { IsClosed:false } &&
            !PresentIntermediates && NextPresentationObserver==default && !NextDisplayUiQuads.HasValue &&
            schedule.Timestamp>Stopwatch.GetTimestamp() ? schedule : default;
    }

    /// <summary>Cancel a scheduled wait if the host abandons this frame.</summary>
    public void CancelScheduledPresent() => nextPresent=default;

    // Borrowed only for this synchronous present, with the timer retained
    // by the caller. Never dispatch window procedures under the render lock.
    struct PresentWait
    {
        public nint Timer;
        public TimeSpan Elapsed;
    }

    [DllImport("kernel32.dll")]
    static extern bool SetWaitableTimer(nint handle,ref long due,int period,nint callback,nint arg,bool resume);
    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(nint handle,uint timeout);

    [UnmanagedCallersOnly(CallConvs=[typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    static unsafe void DelayPresent(PresentWait* wait,ulong deadline,uint boundary)
    {
        if (boundary!=(uint)PresentationBoundary.PresentStart) return;
        try
        {
            long start=Stopwatch.GetTimestamp();
            long ticks=(long)deadline-start;
            if (ticks<=0) return;
            // Keep the hold short even for a malformed or distant deadline.
            long due=-(long)Math.Min(80_000,ticks*((double)TimeSpan.TicksPerSecond/Stopwatch.Frequency));
            if (due>=0 || !SetWaitableTimer(wait->Timer,ref due,0,0,0,false)) return;
            WaitForSingleObject(wait->Timer,10);
            wait->Elapsed=Stopwatch.GetElapsedTime(start);
        }
        catch (Exception) { /* Optional pacing must never unwind across the native callback. */ }
    }
}
