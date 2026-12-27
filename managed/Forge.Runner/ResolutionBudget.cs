using System.Globalization;

namespace Forge;

// One feedback loop per active viewport. The timing ticket may outlive a
// resize or method change. Forget its vote but leave it available to the trace.
internal sealed class ResolutionBudget(double milliseconds)
{
    AdaptiveResolution? policy;
    RenderResolutionRange? limits;
    int applied=100, lowest=100, highest=100, samples, changes;
    public bool Active=>policy!=null;
    public int Percent=>applied;

    public static ResolutionBudget? Parse(Args args)
    {
        if (args.Get("gpu-budget-ms") is not string value) return null;
        if (args.Get("method") is not ("taa" or "dlaa" or "dlss" or "fsr" or "xess") ||
            args.Get("frame-generation")=="on" ||
            !double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out double ms) ||
            !double.IsFinite(ms) || ms<=0)
            throw new ArgumentException("Expected --method taa|dlaa|dlss|fsr|xess and a positive --gpu-budget-ms without frame generation");
        return new(ms);
    }

    public void Configure(ReconstructionController control)
    {
        applied=100;
        policy=null;
        limits=null;
        if (control.Active!=control.Requested.Method) return;
        if (control.Active==ReconstructionMethod.Taa)
            policy=new(milliseconds);
        else if (control.InputRange is { } range)
        {
            // Scale clamps to the exact SDK minimum even if it is fractional.
            int floor=(int)Math.Floor(100*Math.Max((double)range.MinWidth/range.OptimalWidth,
                (double)range.MinHeight/range.OptimalHeight));
            // XeSS can expose its optimum as the minimum. Spend sustained
            // headroom above it, without silently targeting native AA.
            int ceiling=control.Active==ReconstructionMethod.Xess && range.CanIncrease
                ? (int)Math.Floor(100*Math.Min((double)range.MaxWidth/range.OptimalWidth,
                    (double)range.MaxHeight/range.OptimalHeight)) : 100;
            if (!range.CanReduce && ceiling==100) return;
            limits=range;
            policy=new(milliseconds,Math.Max(67,floor),Math.Min(150,ceiling));
        }
    }

    public void Observe(int submitted,in DirectTiming timing)
    {
        if (policy==null || submitted!=policy.Percent || timing.World<=0) return;
        samples++;
        policy.Observe(submitted,timing);
    }

    // Only called before Submit. A sample collected after Submit can only
    // change the following frame, never the active recorder or its jitter.
    public (int Width,int Height) Begin(ReconstructionController control)
    {
        if (policy==null) return (control.RenderWidth,control.RenderHeight);
        var size=limits?.Scale(policy.Percent) ?? policy.SceneSize(control.OutputWidth,control.OutputHeight);
        if (limits!=null && size!=(control.RenderWidth,control.RenderHeight) &&
            !control.TrySetRenderSize(size.Width,size.Height))
            throw new InvalidOperationException("Provider input bounds changed during a frame");
        if (applied!=policy.Percent) changes++;
        applied=policy.Percent;
        lowest=Math.Min(lowest,applied);
        highest=Math.Max(highest,applied);
        return size;
    }

    public object Report()=>new {
        targetMs=milliseconds, active=Active, percent=Percent, lowestPercent=lowest, highestPercent=highest,
        changes, samples, limits
    };
}
