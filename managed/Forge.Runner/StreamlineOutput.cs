using System.Numerics;

namespace Forge;

// Keep the optional SDK lifetime outside the renderer and its reconstruction
// controller. Both use the same module and submit on the window thread.
internal sealed class StreamlineOutput : IDisposable
{
    internal string Library { get; }
    internal StreamlineSession? Live { get; private set; }
    internal bool Wanted { get; private set; }
    internal string Title { get; private set; }="FG unavailable";
    readonly uint generated;
    string reason="";
    long sourceFrames, enabledFrames, observedPresents, additionalPresents, suspendedFrames;
    uint statusFlags;

    internal static void Validate(Args args)
    {
        if (!args.Has("streamline-module"))
        {
            if (args.Has("generated-frames"))
                throw new ArgumentException("--generated-frames requires --streamline-module");
            return;
        }
        if (!args.Has("method") || !args.Has("app-id") || string.IsNullOrWhiteSpace(args.Get("streamline-module")))
            throw new ArgumentException("Expected --method NAME --streamline-module PATH --app-id GUID");
        if (args.Get("method") is ("dlss" or "dlaa") && args.Has("module"))
            throw new ArgumentException("Use only --streamline-module for Streamline DLSS or DLAA");
        if (args.Has("reflex") || args.Get("render-ahead") is ("0" or "adaptive") ||
            args.Get("background-dlss")=="on")
            throw new ArgumentException("Streamline owns Reflex and requires automatic queueing and synchronous DLSS");
        if (args.Get("frame-generation") is not (null or "on" or "off") || args.Int("generated-frames",1)<1)
            throw new ArgumentException("Expected --frame-generation on|off and a positive --generated-frames count");
    }

    internal static StreamlineOutput? Open(Args args)=>args.Get("streamline-module") is string path
        ? new(path,Guid.Parse(args.Get("app-id")!),args.Get("frame-generation")=="on",
            (uint)args.Int("generated-frames",1)) : null;

    internal StreamlineOutput(string path,Guid project,bool wanted,uint count)
    {
        Library=Path.GetFullPath(path);
        Wanted=wanted;
        generated=count;
        try { Live=new StreamlineSession(Library,project); }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or
            EntryPointNotFoundException or NotSupportedException or InvalidOperationException)
        {
            reason=e.Message;
        }
    }

    internal void Attach(nint window,bool sync)
    {
        if (Live is not { } api) return;
        try { api.Attach(window); }
        catch (InvalidOperationException e)
        {
            reason=e.Message;
            Dispose();
            return;
        }
        api.GeneratedFrames=generated;
        api.VSync=sync;
        if (generated>api.Last.MaximumGenerated)
            reason=$"Device allows at most {api.Last.MaximumGenerated} generated frames";
        else if (sync && !api.Last.SupportsVSync)
            reason="Use --vsync off for frame generation on this device";
    }

    internal bool Available(int width,int height)=>Live!=null && reason.Length==0 &&
        Math.Min(width,height)>=Live.Last.MinimumDimension;
    internal void Toggle()=>Wanted=!Wanted;
    internal void Request(bool enabled)=>Wanted=enabled;
    internal int Extra { get; private set; }

    internal void Present(FrameRenderer renderer,int w,int h,Matrix4x4 view,bool running)
    {
        if (Live is not { } api) return;
        bool available=Available(renderer.PresentedWidth,renderer.PresentedHeight);
        bool requested=Wanted && running && available;
        bool enabled=requested && !api.GenerationSuspended;
        if (requested && !enabled) suspendedFrames++;
        api.RetainGenerationResources=Wanted && available;
        api.Present(renderer,w,h,view,.1f,150,enabled);
        var last=api.Last;
        // Only count presentations the driver actually reported on a requested frame.
        Extra=enabled && last.Status==0 && last.Presented>1 ? checked((int)(last.Presented-1)) : 0;
        sourceFrames++;
        statusFlags|=last.Status;
        observedPresents+=last.Presented;
        if (enabled)
        {
            enabledFrames++;
            additionalPresents+=Extra;
        }
        Title=!Wanted ? "FG off" : !available ? "FG unavailable" : !running ? "FG paused" :
            api.GenerationSuspended ? "FG paused (VRAM)" :
            last.Status!=0 ? $"FG status {last.Status}" :
            last.Presented>1 ? $"FG x{last.Presented}" : "FG pending";
    }

    internal object Report()=>new {
        requested=Wanted,attached=Live!=null,reason,generatedFrames=generated,
        sourceFrames,enabledFrames,suspendedFrames,observedPresents,additionalPresents,statusFlags,last=Live?.Last
    };

    public void Dispose()
    {
        Live?.Dispose();
        Live=null;
    }
}
