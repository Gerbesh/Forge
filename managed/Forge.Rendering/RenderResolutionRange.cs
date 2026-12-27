using System.Runtime.InteropServices;

namespace Forge;

/// <summary>Inclusive source dimensions for a single reconstruction feature and fixed output.</summary>
public readonly record struct RenderResolutionRange(int MinWidth,int MinHeight,int OptimalWidth,int OptimalHeight,
    int MaxWidth,int MaxHeight)
{
    public bool CanReduce => MinWidth<OptimalWidth && MinHeight<OptimalHeight;
    public bool CanIncrease => MaxWidth>OptimalWidth && MaxHeight>OptimalHeight;
    public bool Contains(int width,int height) => width>=MinWidth && height>=MinHeight &&
        width<=MaxWidth && height<=MaxHeight;

    /// <summary>Scale both axes from the recommendation, stopping at the first limit.</summary>
    public (int Width,int Height) Scale(int percent)
    {
        if (percent<1) throw new ArgumentOutOfRangeException(nameof(percent));
        if (OptimalWidth<=0 || OptimalHeight<=0) throw new InvalidOperationException("Missing recommendation");
        double min=Math.Max((double)MinWidth/OptimalWidth,(double)MinHeight/OptimalHeight);
        double max=Math.Min((double)MaxWidth/OptimalWidth,(double)MaxHeight/OptimalHeight);
        double scale=Math.Clamp(percent*.01,min,max);
        return ((int)Math.Round(OptimalWidth*scale),(int)Math.Round(OptimalHeight*scale));
    }
}

public abstract unsafe partial class ReconstructionSession
{
    readonly nint queryRange;

    /// <summary>Query between frames. Older modules and native AA report a fixed size.</summary>
    public unsafe RenderResolutionRange InputRange
    {
        get
        {
            nint context=Context;
            if (queryRange!=0 && ModeId!=0)
            {
                int* sizes=stackalloc int[6];
                ((delegate* unmanaged[Cdecl]<nint,int*,void>)queryRange)(context,sizes);
                RenderResolutionRange range=new(sizes[0],sizes[1],sizes[2],sizes[3],sizes[4],sizes[5]);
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
        if (!InputRange.Contains(width,height)) return false;
        if (width!=RenderWidth || height!=RenderHeight) UseSize(width,height,true);
        return true;
    }
}
