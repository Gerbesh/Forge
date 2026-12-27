#if PLAYER
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using Forge.UI;

namespace Forge;

// Keep the Windows board, input, game and saves in place. Draw just the board
// in display pixels, then composite its transparent viewport over the GPU world.
internal sealed partial class DirectWindow
{
    byte[] overlay=[];
    internal int BoardPaints { get; private set; }
    internal int BoardReuses { get; private set; }
    internal bool SameSize(Size size)=>width==size.Width && height==size.Height;

    internal void ChangeDesign(StudioDesign design)
    {
        Menu!.Language(design.Locale);
        design.Lighting.CopyTo(r.Lighting,0);
        r.Grade=Encoding.UTF8.GetString(design.Grade);
        r.Bloom=design.Bloom;
        Invalidate();
    }

    internal unsafe void PaintBoard(int w,int h,Action<Graphics,int,int> paint)
    {
        if (w!=width || h!=height) Resize(w,h);
        fixed (byte* pixels=background)
        {
            using var image=new Bitmap(w,h,w*4,PixelFormat.Format32bppPArgb,(nint)pixels);
            using var g=Graphics.FromImage(image);
            paint(g,w,h);
        }
        Changed();
        BoardPaints++;
    }

    internal void PresentBoard(UiRect view,bool reuse,uint gapMicros,bool playing)
    {
        if (reuse) BoardReuses++;
        else
        {
            int row=view.Width*4;
            if (overlay.Length!=row*view.Height) overlay=new byte[row*view.Height];
            for (int i=0;i<view.Height;i++)
                background.AsSpan(((view.Y+i)*width+view.X)*4,row).CopyTo(overlay.AsSpan(i*row));
        }
        Present(view,gapMicros,null,0,overlay,playing);
    }

    internal Bitmap PaintSettings(OrderPanel panel,UiRect rect,float scale)
    {
        if (Menu!.Update(rect,scale,control,sourceWidth,sourceHeight,Lighting))
            panel.PaintLayout(Menu.Layout!,Menu.Focus);
        return panel.Image;
    }
}

internal sealed partial class Player
{
    DirectWindow? output;
    StreamlineOutput? presentation;
    readonly OrderPanel settings=new();
    readonly RectangleF graphicsHeader=new(708,16,162,36);
    UiRect graphicsPanel;
    UiRect SceneRect=>new(viewport.X,viewport.Y,viewport.Width,viewport.Height);
    bool resumeAfterGraphics;
    bool GraphicsOpen=>output?.Menu?.Visible==true;
    string? graphicsDirectory;

    bool sceneOnly, paintBoard=true;
    int motionSample;

    internal void EnableGraphics(WindowsGraphics.Options options)
    {
        if (World.Flat) return;
        graphicsDirectory=options.Args.Get("graphics-profile");
        DirectWindow Start()
        {
            // Load the interposer before the first D3D12 device. An unsupported
            // adapter or a Vulkan fallback keeps its ordinary swap chain.
            if (options.Streamline is { } file &&
                Environment.GetEnvironmentVariable("WGPU_BACKEND") is null or "" or "dx12")
                presentation=new StreamlineOutput(file,options.ProjectId,false,1);
            try
            {
                return new DirectWindow(Handle,options.Args,Design,presentation,
                    backend=>options.Modules(backend,presentation?.Live!=null),options.Reflex) { MenuKey="F3" };
            }
            catch
            {
                presentation?.Dispose();
                presentation=null;
                throw;
            }
        }
        if (options.PreferredBackend!=null) Environment.SetEnvironmentVariable("WGPU_BACKEND",options.PreferredBackend);
        try { output=Start(); }
        catch (InvalidOperationException) when (options.PreferredBackend!=null)
        {
            // Let wgpu select another adapter if the preferred API is absent.
            FrameRenderer.Shutdown();
            Environment.SetEnvironmentVariable("WGPU_BACKEND",null);
            output=Start();
        }
        DoubleBuffered=false;
        SetStyle(ControlStyles.Opaque,true);
    }

    protected override void OnInvalidated(InvalidateEventArgs e)
    {
        if (!sceneOnly) paintBoard=true;
        base.OnInvalidated(e);
    }

    void BeginGraphicsInput(double seconds)
    {
        if (paused || output is not { Pacing:true } window || WindowState==FormWindowState.Minimized) return;
        // Don't open a driver frame on an idle timer tick that won't paint.
        double next=elapsed+Math.Min(.25,seconds)*speed*session.Hz;
        if (next*window.MotionSamples>=motionSample+1) window.BeforeInput();
    }

    // Only the camera or actor pose has changed. A previously requested UI
    // update must still win when Windows coalesces several invalidations.
    void UpdateSamples()
    {
        if (output==null || WindowState==FormWindowState.Minimized) return;
        int target=Math.Min(output.MotionSamples-1,(int)(elapsed*output.MotionSamples));
        if (motionSample==target && !output.Settling && !output.Sampled) return;
        motionSample=target;
        sceneOnly=!GraphicsOpen;
        try { Invalidate(); }
        finally { sceneOnly=false; }
    }

    void ReleaseGraphics()
    {
        settings.Dispose();
        output?.Dispose();
        output=null;
        presentation?.Dispose();
        presentation=null;
    }

    void PaintGraphics()
    {
        var window=output!;
        long start=Metrics?.Timing==true ? Stopwatch.GetTimestamp() : 0;
        window.BeginRender();
        bool reuse=!paintBoard && window.SameSize(ClientSize) && !GraphicsOpen;
        if (!reuse)
        {
            paintBoard=false;
            window.PaintBoard(ClientSize.Width,ClientSize.Height,(g,w,h)=>PaintBoard(g,w,h));
        }
        window.Prepare(World,SceneRect,selected,angle,zoom,motionSample);
        window.Submit();
        bool playing=!paused && !GraphicsOpen;
        uint gap=!playing || !window.Menu!.Generate ? 0u :
            (uint)Math.Min(32000,500000/session.Hz/window.MotionSamples);
        window.PresentBoard(SceneRect,reuse,gap,playing);
        if (Metrics?.Timing==true) Metrics.Render(Stopwatch.GetElapsedTime(start));
        string title=World.Info.Name+window.Title+window.LatencyTitle+"   /  Forge";
        if (Text!=title) Text=title;
    }

    void DrawGraphicsMenu(Graphics g)
    {
        int Pixel(float v)=>(int)Math.Round(v);
        graphicsPanel=new(Pixel(ox+OrderPanel.X*scale),Pixel(oy+OrderPanel.Y*scale),
            Pixel(OrderPanel.Width*scale),Pixel(OrderPanel.Height*scale));
        var image=output!.PaintSettings(settings,graphicsPanel,scale);
        var before=g.Save();
        g.ResetTransform();
        g.DrawImageUnscaled(image,graphicsPanel.X,graphicsPanel.Y);
        g.Restore(before);
    }

    void ToggleGraphics()
    {
        if (output==null) return;
        if (GraphicsOpen)
        {
            paused=!resumeAfterGraphics;
            watch.Restart();
        }
        else
        {
            output.SnapshotLatency();
            resumeAfterGraphics=!paused;
            paused=true;
            dragging=false;
            Capture=false;
            contact.Cancel();
        }
        output.Menu!.Toggle(output.Requested,output.Lighting);
        Invalidate();
    }

    void GraphicsAction(string? action)
    {
        if (action=="back") { ToggleGraphics(); return; }
        if (action!=null && output!.Menu!.Choose(action) is { } choice)
            output.ApplyGraphics(choice);
        Invalidate();
    }

    void NavigateGraphics(UiButtons button)
    {
        var menu=output!.Menu!;
        if (button==UiButtons.Back) ToggleGraphics();
        else if (button==UiButtons.Confirm) GraphicsAction(menu.Focus);
        else if (button is UiButtons.Previous or UiButtons.Next)
        {
            menu.Move(button==UiButtons.Next ? 1 : -1);
            Invalidate();
        }
    }

    bool GraphicsKey(KeyEventArgs e)
    {
        if (output==null) return false;
        if (e.KeyCode==Keys.F3) { ToggleGraphics(); return true; }
        if (e.KeyCode==Keys.F12) { CaptureGraphics(); return true; }
        if (!GraphicsOpen) return false;
        switch (e.KeyCode)
        {
            case Keys.Escape: NavigateGraphics(UiButtons.Back); break;
            case Keys.Enter: case Keys.Space: NavigateGraphics(UiButtons.Confirm); break;
            case Keys.Tab when e.Shift: case Keys.Left: case Keys.Up: NavigateGraphics(UiButtons.Previous); break;
            case Keys.Tab: case Keys.Right: case Keys.Down: NavigateGraphics(UiButtons.Next); break;
        }
        return true;
    }

    void CaptureGraphics()
    {
        if (graphicsDirectory==null) return;
        var folder=Directory.CreateDirectory(Path.Combine(graphicsDirectory,"screens"));
        string path=Path.Combine(folder.FullName,Guid.NewGuid().ToString("N"));
        int w=ClientSize.Width,h=ClientSize.Height;
        byte[] image=new byte[checked(w*h*4)];
        output!.Screenshot(image);
        FrameArchive.WritePng(path+".png",w,h,image);
        if (Environment.GetEnvironmentVariable("FORGE_QA_RESOLUTION")!=null)
            Wire.Atomic(path+".json",JsonSerializer.SerializeToUtf8Bytes(new {
                width=w,height=h,World.Tick,selected,device=FrameRenderer.Device,
                locale=Design.Locale,light=Design.Light,output.BoardPaints,output.BoardReuses,reconstruction=output.Report(),reflex=output.LatencyReport()
            },Wire.Json));
    }
}
#endif
