using System.Runtime.InteropServices;
using Forge.UI;

namespace Forge;

internal sealed partial class Player
{
    enum Device { Keyboard, Controller, Touch }
    Device device;
    readonly MenuControllers controllers=new();
    Point orderOrigin;
    readonly UiContact contact=new();

    void UseDevice(Device value)
    {
        if (value==device) return;
        device=value;
        Invalidate();
    }

    void Navigate(UiButtons button)
    {
#if PLAYER
        if (GraphicsOpen) { NavigateGraphics(button); return; }
#endif
        switch (button)
        {
            case UiButtons.Back:
                selected=World.Info.Actor;
                focused=null;
                showComparison=false;
                ToLive();
                Changed();
                break;
            case UiButtons.Previous:
            case UiButtons.Next:
                focused=UiLayout.Move(FocusOrder,focused,button==UiButtons.Next?1:-1);
                Invalidate();
                break;
            case UiButtons.Confirm:
                var available=FocusOrder;
                var action=focused??available.FirstOrDefault();
                if (action!=null && available.Contains(action)) Act(new(action));
                break;
        }
    }

    void ReadControllers()
    {
        if (Design.Panel==null || !ContainsFocus) return;
        var button=controllers.Poll();
        if (button==UiButtons.None) return;
        UseDevice(Device.Controller);
        Navigate(button);
    }

    string? OrderActionAt(Point point)
    {
#if PLAYER
        if (GraphicsOpen) return null;
#endif
        if (Design.Panel==null || orderPanel.Layout==null) return null;
        return orderPanel.Layout.Hit(point.X-orderOrigin.X,point.Y-orderOrigin.Y);
    }

    protected override void OnDeactivate(EventArgs e)
    {
#if !PLAYER
        ExitRegion();
        if (sketch is { Dragging:true }) CloseTools();
#endif
        contact.Cancel();
#if PLAYER
        resumeAfterGraphics=false;
#endif
        controllers.Reset();
        base.OnDeactivate(e);
    }

    protected override void WndProc(ref Message m)
    {
        const int Down=0x246,Update=0x245,Up=0x247,CaptureChanged=0x24c;
        const int Primary=0x2000,Cancelled=0x8000;
        // Suppress OS auto-repeat for the commit key, including repeats after a state change.
        if (m.Msg==0x100 && m.WParam==(nint)Keys.Enter && (m.LParam.ToInt64() & (1L<<30))!=0) return;
#if !PLAYER
        if (m.Msg==0x100 && (m.WParam==(nint)Keys.F6 || m.WParam==(nint)Keys.F7 || m.WParam==(nint)Keys.F8) &&
            (m.LParam.ToInt64() & (1L<<30))!=0) return;
        if ((measuring || sketch!=null || sourcePane!=null) && m.Msg is Down or Update or Up or CaptureChanged) return;
#endif
        if (m.Msg is Down or Update or Up or CaptureChanged)
        {
            int id=(int)(m.WParam.ToInt64() & 65535);
            int flags=(int)(m.WParam.ToInt64()>>16);
            bool mine=contact.Owns(id);
            if (mine && ((flags&Cancelled)!=0 || m.Msg==CaptureChanged))
            {
                contact.Cancel();
                return;
            }
            if (m.Msg==Down && (flags&Cancelled)==0 &&
                contact.Begin(id,OrderActionAt(ClientPoint(m.LParam)),(flags&Primary)!=0))
            {
                UseDevice(Device.Touch);
                return;
            }
            if (mine)
            {
                // Consume the whole sequence to prevent a second click from mouse promotion.
                if (m.Msg==Up)
                {
                    var action=contact.End(id,OrderActionAt(ClientPoint(m.LParam)));
                    if (action!=null && World.CanApply(action)) Guard(()=>Act(new(action)));
                }
                return;
            }
        }
        base.WndProc(ref m);
    }

    Point ClientPoint(nint packed) => PointToClient(new Point(
        unchecked((short)packed.ToInt64()),unchecked((short)(packed.ToInt64()>>16))));
}

/// <summary>Windows XInput adapter. D-pad, south and east buttons, no analog drift.</summary>
internal sealed class MenuControllers
{
    [StructLayout(LayoutKind.Sequential)]
    struct State
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger,RightTrigger;
        public short LeftX,LeftY,RightX,RightY;
    }

    [DllImport("xinput1_4.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint XInputGetState(uint index,out State state);

    readonly UiGamepad[] pads=[new(),new(),new(),new()];
    readonly long[] probe=new long[4];
    bool unavailable=Environment.GetEnvironmentVariable("FORGE_QA_RESOLUTION")!=null;

    internal void Reset()
    {
        foreach (var pad in pads) pad.Read(null);
    }

    internal UiButtons Poll()
    {
        if (unavailable) return UiButtons.None;
        long now=Environment.TickCount64;
        var result=UiButtons.None;
        for (int i=0;i<pads.Length;i++)
        {
            if (now<probe[i]) continue;
            State state;
            try
            {
                if (XInputGetState((uint)i,out state)!=0)
                {
                    pads[i].Read(null);
                    probe[i]=now+2000;
                    continue;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                unavailable=true;
                return UiButtons.None;
            }
            var value=UiButtons.None;
            if ((state.Buttons & 1)!=0) value|=UiButtons.Previous;
            if ((state.Buttons & 2)!=0) value|=UiButtons.Next;
            if ((state.Buttons & 0x1000)!=0) value|=UiButtons.Confirm;
            if ((state.Buttons & 0x2000)!=0) value|=UiButtons.Back;
            var press=pads[i].Read(value);
            if (result==UiButtons.None) result=press;
        }
        return result;
    }
}
