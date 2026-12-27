using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Forge;

public enum DlssMode { Dlaa, Quality, Balanced, Performance, UltraPerformance }

/// <summary>Inclusive source dimensions for a single DLSS feature and fixed output.</summary>
public readonly record struct DlssResolutionRange(int MinWidth,int MinHeight,int OptimalWidth,int OptimalHeight,
    int MaxWidth,int MaxHeight)
{
    public bool CanReduce => MinWidth<OptimalWidth && MinHeight<OptimalHeight;
    public bool Contains(int width,int height) => width>=MinWidth && height>=MinHeight &&
        width<=MaxWidth && height<=MaxHeight;

    /// <summary>Scale both axes from the recommendation, stopping at the first limit.</summary>
    public (int Width,int Height) Scale(int percent)
    {
        if (percent is <1 or >100) throw new ArgumentOutOfRangeException(nameof(percent));
        if (OptimalWidth<=0 || OptimalHeight<=0) throw new InvalidOperationException("Missing recommendation");
        double scale=Math.Max(percent*.01,Math.Max((double)MinWidth/OptimalWidth,(double)MinHeight/OptimalHeight));
        return ((int)Math.Round(OptimalWidth*scale),(int)Math.Round(OptimalHeight*scale));
    }
}

/// <summary>Optional NVIDIA DLSS Super Resolution integration. Dispose before shutdown.</summary>
public sealed class DlssSession : ReconstructionSession
{
    readonly nint queryRange;

    internal DlssSession(FrameRenderer renderer, Binding binding) : base(renderer,binding)
        => NativeLibrary.TryGetExport(binding.Library,"forge_dlss_range",out queryRange);

    /// <summary>Query between frames. Older modules and DLAA report a fixed size.</summary>
    public unsafe DlssResolutionRange Range
    {
        get
        {
            nint context=Context;
            if (queryRange!=0 && Mode!=DlssMode.Dlaa)
            {
                int* sizes=stackalloc int[6];
                ((delegate* unmanaged[Cdecl]<nint,int*,void>)queryRange)(context,sizes);
                DlssResolutionRange range=new(sizes[0],sizes[1],sizes[2],sizes[3],sizes[4],sizes[5]);
                if (range.OptimalWidth==OptimalWidth && range.OptimalHeight==OptimalHeight &&
                    range.MinWidth>0 && range.MinHeight>0 && range.MaxWidth<=OutputWidth &&
                    range.MaxHeight<=OutputHeight && range.Contains(OptimalWidth,OptimalHeight)) return range;
            }
            return new(OptimalWidth,OptimalHeight,OptimalWidth,OptimalHeight,OptimalWidth,OptimalHeight);
        }
    }

    /// <summary>Change only the next source dimensions. Use between frames,
    /// keep the projection aspect tied to the output, and submit at RenderWidth × RenderHeight.
    /// No feature reinitialization, fence wait or camera cut. Invalid sizes leave the session intact.</summary>
    public bool TrySetRenderSize(int width,int height)
    {
        if (!Range.Contains(width,height)) return false;
        if (width!=RenderWidth || height!=RenderHeight) UseSize(width,height,true);
        return true;
    }

    public DlssMode Mode => (DlssMode)ModeId;

    /// <summary>Change quality, output size or depth convention between frames.</summary>
    public bool TryConfigure(int width, int height, DlssMode mode, out string reason)
        => Configure(width,height,mode,out reason);

    /// <summary>Use the absolute path of a trusted ForgeDlss.dll module beside the signed
    /// nvngx_dlss.dll runtime. Supply the game’s stable, nonempty project GUID.
    /// On failure no native effect is installed. The host chooses its fallback.</summary>
    public static bool TryEnable(FrameRenderer renderer, string library, Guid project, int width, int height,
        DlssMode mode, [NotNullWhen(true)] out DlssSession? session, out string reason)
        => Start(renderer,library,project,"forge_dlss_","nvngx_dlss.dll",width,height,mode,
            static (r,b) => new DlssSession(r,b),out session,out reason);
}
