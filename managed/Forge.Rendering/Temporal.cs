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
    int cycles=3;
    Vector2[]? customJitter;
    int PhaseCount => customJitter?.Length ?? Pattern.Length/2;
    int accumulationFrames => cycles*PhaseCount;

    /// <summary>Keep built-in TAA history across source resizes at constant output.
    /// The projection must follow the display aspect. Native effects opt in separately.</summary>
    public bool DynamicTemporalResolution { get; set; }
    bool VariableRaster => temporal && (Dx12Effect.Record!=0
        ? Dx12Effect.Reconstruct && Dx12Effect.DynamicInput
        : VulkanEffect.Record!=0 ? VulkanEffect.Reconstruct && VulkanEffect.DynamicInput
        : DynamicTemporalResolution);

    // External reconstruction can require a longer cycle as the ratio of
    // output pixels to input pixels grows. Keep the normal eight taps intact.
    internal void SetReconstructionJitter(int count,bool preserveHistory=false)
    {
        static float RadicalInverse(int sample,int radix)
        {
            float sum=0, step=1f/radix;
            for(;sample!=0;sample/=radix,step/=radix)sum+=step*(sample%radix);
            return sum;
        }
        if(count is <0 or >128)throw new ArgumentOutOfRangeException(nameof(count));
        customJitter=count==0?null:new Vector2[count];
        for(int i=0;i<count;i++)
            customJitter![i]=new(RadicalInverse(i+1,2)-.5f,RadicalInverse(i+1,3)-.5f);
        stableFrames=0;
        if (preserveHistory) phase%=PhaseCount;
        else ResetMotionHistory();
    }
    int stableFrames;
    ulong priorRevision;
    DrawRange[] priorRanges=[];
    int rangeCount;
    TemporalFrame submittedTemporal;
    bool cameraMoved;

    // Compare matched geometry and the centred camera only. Temporal jitter,
    // a new raster size or an opening menu alone do not warrant an extra swap.
    internal bool InterpolationMotion(bool animated)
    {
        if (!onGpu || PresentedWidth!=0 || !temporal || DebugTemporal || history==null ||
            submittedTemporal.Previous==0 || LastSceneReused && !animated) return false;
        // SubmitTracked clears its temporary PreviousPositions after Submit.
        // Match the token so a subsequent ordinary submission cannot inherit motion.
        if (animated || cameraMoved || HasTrackedScene && TrackedMovingVertices>0) return true;
        for (int i=0;i<history.Count;i++)
        {
            var prior=history.Models[i];
            if (prior!=default && prior!=history.Poses[i].Model) return true;
        }
        var previous=PreviousPositions.Span;
        if (previous.Length==lastCount-staticCount)
            for (int i=0;i<previous.Length;i++)
            {
                var p=previous[i];
                if (p.W>0 && new Vector3(p.X,p.Y,p.Z)!=buffer[staticCount+i].Position) return true;
            }
        return false;
    }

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

    /// <summary>Resolve the leading BeforeReconstruction and tracked world
    /// planes with built-in TAA, including fallback from a declined native pass.
    /// The remaining overlays and HUD always stay at display resolution.</summary>
    public bool TemporalWorldPlanes { get; set; }
    uint TemporalFlags => (DebugTemporal?1u:0u) | (TemporalWorldPlanes?2u:0u);

    /// <summary>Number of sampling cycles before holding a stationary
    /// view. Use one cycle for interactive editing. The default is three.</summary>
    public int TemporalCycles
    {
        get => cycles;
        set
        {
            if(value is <1 or >16)throw new ArgumentOutOfRangeException(nameof(value));
            if(value!=TemporalCycles)stableFrames=0;
            cycles=value;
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
        bool discontinuity=resized && (!VariableRaster || old.Reversed!=ReversedZ);
        if(discontinuity)phase=0;
        // After complete cycles hold the last sample on static geometry.
        // This only selects the raster displacement. The renderer still checks
        // *all* inputs (including lighting and grade) before reusing a surface.
        var visible=CollectionsMarshal.AsSpan(ranges);
        cameraMoved=lastCamera!=vp;
        bool stationary=!resized && submittedTemporal.Current!=0 && old.Origin.W>0 &&
            !cameraMoved && revision==priorRevision && visible.SequenceEqual(priorRanges.AsSpan(0,rangeCount)) &&
            old.Count==Transforms.Length && lastCount==staticCount+stream.Length &&
            MemoryMarshal.AsBytes(stream).Length+Transforms.Length*80<=512*1024 &&
            MemoryMarshal.AsBytes(Transforms.Span).SequenceEqual(MemoryMarshal.AsBytes(old.Poses.AsSpan(0,old.Count))) &&
            MemoryMarshal.AsBytes(stream).SequenceEqual(MemoryMarshal.AsBytes(buffer.AsSpan(staticCount,stream.Length)));
        stableFrames=stationary ? Math.Min(stableFrames+1,accumulationFrames+1) : 0;
        priorRevision=revision;
        if(priorRanges.Length<visible.Length)Array.Resize(ref priorRanges,visible.Length);
        visible.CopyTo(priorRanges);
        rangeCount=visible.Length;
        var offset=stableFrames>=accumulationFrames ? SampleOffset :
            customJitter?[phase] ?? new Vector2(Pattern[phase*2],Pattern[phase*2+1])/16;
        vp*=Matrix4x4.CreateTranslation(2*offset.X/width,-2*offset.Y/height,0);
        return new(){Previous=!discontinuity && old.Origin.W>0?submittedTemporal.Current:0,Offset=offset};
    }
}
