using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Forge;

/// <summary>Interruptible wait for a capped Windows game loop. Use on the
/// window thread between frames, outside the render callback. Does not
/// dispatch messages, change the system clock resolution or spin.</summary>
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

    public void Dispose()=>timer.Dispose();
}
