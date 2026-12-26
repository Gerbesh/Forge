using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

public sealed partial class FrameRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    struct TemporalFrame
    {
        public ulong Current, Previous;
        public Vector2 Offset;
        public uint Debug;
    }

    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_present_temporal(WindowFrame* frame,
        int width,int height,ulong revision,byte* filter,int length,byte* foreground,
        Vector4* parameters,TemporalFrame* temporal);

    // Centred eight-point sequence in scene pixels. The offsets cancel in
    // pairs and have distinct x and y coordinates over the complete cycle.
    static ReadOnlySpan<sbyte> Pattern => [-7,-1, 7,1, -3,5, 3,-5, 1,7, -1,-7, 5,3, -5,-3];
    bool temporal;
    int phase;
    int accumulationFrames=24;
    int stableFrames;
    ulong priorRevision;
    DrawRange[] priorRanges=[];
    int rangeCount;
    TemporalFrame submittedTemporal;

    /// <summary>Accumulate the reprojected 3D image at output resolution during
    /// Present or PresentScaled. Implies MotionVectors. Draw, picking, overlay
    /// projection and UI stay centred. Set before submitting the view.</summary>
    public bool TemporalReconstruction
    {
        get => temporal;
        set
        {
            if(temporal==value)return;
            temporal=value;
            UpdateMotionMode();
            ResetMotionHistory();
        }
    }

    /// <summary>Show accepted history in green and rejected history in red,
    /// before compositing HUD and overlays. Does not change the stored colour.</summary>
    public bool DebugTemporal { get; set; }

    /// <summary>Number of eight-sample cycles before holding a stationary
    /// view. Use one cycle for interactive editing. The default is three.</summary>
    public int TemporalCycles
    {
        get => accumulationFrames/8;
        set
        {
            if(value is <1 or >16)throw new ArgumentOutOfRangeException(nameof(value));
            if(value!=TemporalCycles)stableFrames=0;
            accumulationFrames=value*8;
        }
    }

    /// <summary>Raster displacement of this submission in scene pixels, Y down.
    /// Motion XY includes the change in offsets between frames.</summary>
    public Vector2 SampleOffset => submittedTemporal.Offset;

    TemporalFrame PrepareTemporal(int width,int height,ref Matrix4x4 vp,ReadOnlySpan<Vertex> stream)
    {
        if(!temporal)return default;
        if(DebugMotion)throw new InvalidOperationException("Use DebugTemporal or disable temporal reconstruction for DebugMotion");
        var old=history!;
        bool resized=Width!=width || Height!=height || old.Reversed!=ReversedZ;
        if(resized)phase=0;
        // After complete cycles hold the last sample on static geometry.
        // This only selects the raster displacement. The renderer still checks
        // *all* inputs (including lighting and grade) before reusing a surface.
        var visible=CollectionsMarshal.AsSpan(ranges);
        bool stationary=!resized && submittedTemporal.Current!=0 && old.Origin.W>0 &&
            lastCamera==vp && revision==priorRevision && visible.SequenceEqual(priorRanges.AsSpan(0,rangeCount)) &&
            old.Count==Transforms.Length && lastCount==staticCount+stream.Length &&
            MemoryMarshal.AsBytes(stream).Length+Transforms.Length*80<=512*1024 &&
            MemoryMarshal.AsBytes(Transforms.Span).SequenceEqual(MemoryMarshal.AsBytes(old.Poses.AsSpan(0,old.Count))) &&
            MemoryMarshal.AsBytes(stream).SequenceEqual(MemoryMarshal.AsBytes(buffer.AsSpan(staticCount,stream.Length)));
        stableFrames=stationary ? Math.Min(stableFrames+1,accumulationFrames+1) : 0;
        priorRevision=revision;
        if(priorRanges.Length<visible.Length)Array.Resize(ref priorRanges,visible.Length);
        visible.CopyTo(priorRanges);
        rangeCount=visible.Length;
        var offset=stableFrames>=accumulationFrames ? SampleOffset : new Vector2(Pattern[phase],Pattern[phase+1])/16;
        vp*=Matrix4x4.CreateTranslation(2*offset.X/width,-2*offset.Y/height,0);
        return new(){Previous=old.Origin.W>0?submittedTemporal.Current:0,Offset=offset};
    }
}
