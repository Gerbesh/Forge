using System.Diagnostics.CodeAnalysis;

namespace Forge;

public enum DlssMode { Dlaa, Quality, Balanced, Performance, UltraPerformance }

/// <summary>Inclusive source dimensions for a single DLSS feature and fixed output.</summary>
public readonly record struct DlssResolutionRange(int MinWidth,int MinHeight,int OptimalWidth,int OptimalHeight,
    int MaxWidth,int MaxHeight)
{
    internal DlssResolutionRange(RenderResolutionRange r) : this(r.MinWidth,r.MinHeight,r.OptimalWidth,
        r.OptimalHeight,r.MaxWidth,r.MaxHeight) { }

    RenderResolutionRange Limits=>new(MinWidth,MinHeight,OptimalWidth,OptimalHeight,MaxWidth,MaxHeight);
    public bool CanReduce=>Limits.CanReduce;
    public bool Contains(int width,int height)=>Limits.Contains(width,height);
    public (int Width,int Height) Scale(int percent)
    {
        if (percent is <1 or >100) throw new ArgumentOutOfRangeException(nameof(percent));
        return Limits.Scale(percent);
    }
}

/// <summary>Optional NVIDIA DLSS Super Resolution integration. Dispose before shutdown.</summary>
public sealed class DlssSession : ReconstructionSession
{
    [System.Runtime.InteropServices.DllImport("forge_renderer")]
    static extern uint forge_renderer_dynamic_guides();

    // Older hosts only know v6, even if a newer module is installed.
    static string RangeSymbol(bool guided)
    {
        if (guided)
        {
            try { if (forge_renderer_dynamic_guides()!=0) return "forge_dlss_guided_range"; }
            catch (EntryPointNotFoundException) { }
        }
        return "forge_dlss_range";
    }

    internal DlssSession(FrameRenderer renderer, Binding binding,bool guided=false)
        : base(renderer,binding,RangeSymbol(guided),rayGuides:guided) => RayReconstruction=guided;

    public bool RayReconstruction { get; }

    /// <summary>Enable NVIDIA DLSS Ray Reconstruction with the optional dual-runtime module.
    /// Set renderer.RayCamera and enable Reflectors or RayIndirect before submitting.
    /// Without ray guides the frame falls back to TAA and LastNativeStatus reports Declined.</summary>
    public static bool TryEnableRayReconstruction(FrameRenderer renderer,string library,Guid project,
        int width,int height,DlssMode mode,[NotNullWhen(true)] out DlssSession? session,out string reason)
        => Start(renderer,library,project,ReconstructionMethod.Dlss,width,height,mode,
            static (r,b)=>new DlssSession(r,b,true),out session,out reason,rayGuides:true);

    public DlssResolutionRange Range=>new(InputRange);

    public DlssMode Mode => (DlssMode)ModeId;

    /// <summary>Change quality, output size or depth convention between frames.</summary>
    public bool TryConfigure(int width, int height, DlssMode mode, out string reason)
        => Configure(width,height,mode,out reason);

    /// <summary>Use the absolute path of a trusted ForgeDlss.dll module beside the signed
    /// nvngx_dlss.dll runtime. Supply the game’s stable, nonempty project GUID.
    /// On failure no native effect is installed. The host chooses its fallback.</summary>
    public static bool TryEnable(FrameRenderer renderer, string library, Guid project, int width, int height,
        DlssMode mode, [NotNullWhen(true)] out DlssSession? session, out string reason)
        => Start(renderer,library,project,ReconstructionMethod.Dlss,width,height,mode,
            static (r,b) => new DlssSession(r,b),out session,out reason);
}
