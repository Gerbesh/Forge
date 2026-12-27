using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Forge;

public enum IdleFrameWait
{
    /// <summary>The wait is complete. The host can proceed.</summary>
    Ready,
    /// <summary>Return to the host message pump. A message is queued.</summary>
    Dispatch,
    /// <summary>The wake left no queued message. Recheck window state and time.</summary>
    Recheck
}

/// <summary>Interruptible wait for a capped Windows game loop. Use on the
/// window thread between frames, outside the render callback. Does not
/// change the system clock resolution or spin.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowFramePacer : IDisposable
{
    const uint HighResolution=2, ModifyAndWait=0x100002;
    const uint AllInput=0x04ff, InputAvailable=4;
    readonly SafeWaitHandle timer;

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes,nint name,uint flags,uint access);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetWaitableTimer(SafeWaitHandle timer,ref long due,int period,nint callback,nint arg,bool resume);
    [DllImport("user32.dll",SetLastError=true)]
    static extern uint MsgWaitForMultipleObjectsEx(uint count,ref nint handles,uint timeout,uint mask,uint flags);

    [DllImport("user32.dll",ExactSpelling=true)]
    static extern unsafe bool PeekMessageW(nint* message,nint window,uint min,uint max,uint remove);

    public WindowFramePacer()
    {
        timer=CreateWaitableTimerExW(0,0,HighResolution,ModifyAndWait);
        if (!timer.IsInvalid) return;
        timer.Dispose();
        timer=CreateWaitableTimerExW(0,0,0,ModifyAndWait);
        if (timer.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>Wait for the remaining frame budget (up to one second).
    /// False means the host should pump pending messages and recompute
    /// the remaining time. True means the deadline has arrived.</summary>
    public bool Wait(TimeSpan remaining)
    {
        ObjectDisposedException.ThrowIf(timer.IsClosed,this);
        if (remaining<=TimeSpan.Zero) return true;
        if (remaining>TimeSpan.FromSeconds(1)) throw new ArgumentOutOfRangeException(nameof(remaining));
        long due=-remaining.Ticks;
        if (!SetWaitableTimer(timer,ref due,0,0,0,false)) throw new Win32Exception(Marshal.GetLastWin32Error());
        bool held=false;
        try
        {
            timer.DangerousAddRef(ref held);
            var handle=timer.DangerousGetHandle();
            return MsgWaitForMultipleObjectsEx(1,ref handle,uint.MaxValue,AllInput,InputAvailable) switch {
                0=>true, 1=>false,
                _=>throw new Win32Exception(Marshal.GetLastWin32Error())
            };
        }
        finally { if (held) timer.DangerousRelease(); }
    }

    /// <summary>For idle handlers that would otherwise return to WaitMessage.
    /// After an interruption check the queue without removing posted messages.
    /// Unlike Wait, this may run window procedures for synchronous SendMessage
    /// calls. On Recheck, revalidate the loop conditions before waiting again.</summary>
    public unsafe IdleFrameWait WaitIdle(TimeSpan remaining)
    {
        if (Wait(remaining)) return IdleFrameWait.Ready;
        // A system event or a synchronous send can wake the thread without
        // posting anything. Returning to WaitMessage then loses this deadline.
        nint* message=stackalloc nint[8]; // MSG, for either pointer width
        return PeekMessageW(message,0,0,0,0) ? IdleFrameWait.Dispatch : IdleFrameWait.Recheck;
    }

    /// <summary>Before sampling input, wait up to the remaining budget for the
    /// next native slot. Ready means the slot is available or the deadline
    /// expired. Present retains its normal busy fallback. On Dispatch pump
    /// messages, on Recheck revalidate host state. Keep the original deadline
    /// across interruptions. Has the same reentrancy rules as WaitIdle.</summary>
    public IdleFrameWait WaitNativeSlotIdle(TimeSpan remaining)
    {
        ObjectDisposedException.ThrowIf(timer.IsClosed,this);
        if (remaining>TimeSpan.FromSeconds(1)) throw new ArgumentOutOfRangeException(nameof(remaining));
        long start=Stopwatch.GetTimestamp();
        while (remaining>TimeSpan.Zero && !FrameRenderer.PollNativeSlot())
        {
            var left=remaining-Stopwatch.GetElapsedTime(start);
            if (left<=TimeSpan.Zero) break;
            var status=WaitIdle(TimeSpan.FromTicks(Math.Min(left.Ticks,TimeSpan.TicksPerMillisecond/2)));
            if (status!=IdleFrameWait.Ready) return status;
        }
        return IdleFrameWait.Ready;
    }

    /// <summary>Reserve a short wait after GPU submission, just before the next
    /// window Present. The deadline is absolute in Stopwatch ticks. One-shot,
    /// even if validation fails. Keep this pacer alive through Present. A late
    /// request, existing observer, external display or generated pair wins
    /// over this optional wait. No messages are dispatched under the GPU lock.</summary>
    public bool TrySchedulePresent(FrameRenderer renderer,long timestamp)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ObjectDisposedException.ThrowIf(timer.IsClosed,this);
        return renderer.SchedulePresent(timer,timestamp);
    }

    public void Dispose()=>timer.Dispose();
}
