using System.Runtime.InteropServices;
using Forge.UI;

namespace Forge;

// SDL owns the Win32 window and input. Only Forge owns the swap chain.
// Never create an SDL renderer for this HWND.
internal sealed partial class DirectWindow
{
    // SDL2 SDL_SysWMinfo: 3-byte version, aligned subsystem, 64-byte union.
    [StructLayout(LayoutKind.Explicit,Size=72)]
    struct WindowInfo
    {
        [FieldOffset(4)] public int Subsystem;
        [FieldOffset(8)] public nint Window;
    }

    [DllImport("SDL2",CallingConvention=CallingConvention.Cdecl)]
    static extern void SDL_GetVersion(ref WindowInfo info);
    [DllImport("SDL2",CallingConvention=CallingConvention.Cdecl)]
    static extern int SDL_GetWindowWMInfo(nint window,ref WindowInfo info);

    [DllImport("SDL2",EntryPoint="SDL_WaitEventTimeout",CallingConvention=CallingConvention.Cdecl)]
    static extern int WaitWithoutRemoval(nint ignored,int ms);
    [DllImport("SDL2",CallingConvention=CallingConvention.Cdecl)]
    static extern int SDL_PeepEvents(out Sdl.Event ev,int count,int action,uint first,uint last);

    internal static DirectWindow FromSdl(nint window,Args args,StudioDesign design,StreamlineOutput? stream)
    {
        WindowInfo info=default;
        SDL_GetVersion(ref info);
        if (SDL_GetWindowWMInfo(window,ref info)==0 || info.Subsystem!=1 || info.Window==0)
            throw new InvalidOperationException("Expected an SDL2 Win32 window for direct presentation");
        return new DirectWindow(info.Window,args,design,stream);
    }

    internal void PaintMenu(WindowUi ui,StreamingLayer card,UiRect panel,float scale)
    {
        if (Menu!.Update(panel,scale,control,sourceWidth,sourceHeight,Lighting))
            ui.Paint(card,Menu.Layout!,Menu.Focus,this,panel);
    }
    // SDL can wake without consuming input. Leave the first actionable event in
    // the queue until the driver has paced the frame, then drain the fresh batch.
    internal bool WaitInput(int ms,bool dragging,out Sdl.Event ev)
    {
        ev=default;
        if (WaitWithoutRemoval(0,ms)==0) return false;
        return PollInput(dragging,out ev);
    }

    internal bool PollInput(bool dragging,out Sdl.Event ev)
    {
        if (!sampling && Pacing && SDL_PeepEvents(out var head,1,1,0,65535)>0)
        {
            bool redraw=head.Type switch {
                0x200=>head.WindowEvent!=14,
                0x300=>head.Repeat==0 && !(head.Scan==20 && (head.Modifiers & 0xC0)!=0),
                0x400=>dragging, 0x401=>head.Button==1, 0x403=>true, _=>false
            };
            if (redraw) BeforeInput();
        }
        return Sdl.SDL_PollEvent(out ev)!=0;
    }
}
