namespace Forge;

/// <summary>Per-view feedback from direct GPU timestamps. The application owns the
/// timer stream and presents at its original resolution. This class never waits
/// for a result or adjusts the frame limiter, projection or UI scale.</summary>
public sealed class AdaptiveResolution
{
    static readonly int[] defaultSteps = [100,85,77,67];
    readonly int[] steps = defaultSteps;
    readonly int nominal;
    int step, samples, high, low, recovery, settling;
    double budget;

    /// <param name="budgetMilliseconds">GPU budget for World + Screen, excluding
    /// optional screen filters, window blit, CPU work and display wait.</param>
    public AdaptiveResolution(double budgetMilliseconds) => BudgetMilliseconds=budgetMilliseconds;

    /// <summary>Fit up to three reductions above a provider's minimum percentage
    /// of the base input dimensions. Round the actual size to the provider limits.</summary>
    public AdaptiveResolution(double budgetMilliseconds,int minimumPercent) : this(budgetMilliseconds)
    {
        if(minimumPercent is <67 or >100)throw new ArgumentOutOfRangeException(nameof(minimumPercent));
        if(minimumPercent==67)return;
        int span=100-minimumPercent;
        int count=Math.Min(3,(span+9)/10);
        steps=new int[count+1];
        steps[0]=100;
        for(int i=1;i<=count;i++)steps[i]=100-(i*span+count/2)/count;
    }

    /// <summary>Also allow a higher input when a provider's recommendation
    /// is its minimum. Always start at 100% and recover one step at a time.</summary>
    public AdaptiveResolution(double budgetMilliseconds,int minimumPercent,int maximumPercent)
        : this(budgetMilliseconds,minimumPercent)
    {
        if(maximumPercent is <100 or >150)throw new ArgumentOutOfRangeException(nameof(maximumPercent));
        if(maximumPercent==100)return;
        int span=maximumPercent-100;
        nominal=step=(span+9)/10;
        int[] extended=new int[nominal+steps.Length];
        steps.CopyTo(extended,nominal);
        for(int i=1;i<=nominal;i++)extended[nominal-i]=100+(i*span+nominal/2)/nominal;
        steps=extended;
    }

    /// <summary>Changing the target discards old votes but preserves the current scale.</summary>
    public double BudgetMilliseconds
    {
        get => budget;
        set
        {
            if(!double.IsFinite(value) || value<=0)
                throw new ArgumentOutOfRangeException(nameof(value));
            if(budget==value)return;
            budget=value;
            ClearWindow();
        }
    }

    public int Percent => steps[step];

    /// <summary>Dimensions of the world relative to the game's chosen base resolution.</summary>
    public (int Width,int Height) SceneSize(int baseWidth,int baseHeight)
    {
        if(baseWidth is <1 or >8192)throw new ArgumentOutOfRangeException(nameof(baseWidth));
        if(baseHeight is <1 or >8192 || baseWidth*baseHeight>16_777_216)
            throw new ArgumentOutOfRangeException(nameof(baseHeight));
        int w=Math.Max(1,baseWidth*Percent/100), h=Math.Max(1,baseHeight*Percent/100);
        if(w>8192 || h>8192 || w*h>16_777_216)
            throw new ArgumentOutOfRangeException(nameof(baseWidth),"Scaled surface exceeds rendering limits");
        return (w,h);
    }

    /// <summary>Start a new view at the base resolution. Discard outstanding tickets
    /// from the old view in the caller, even if they had the same percentage.</summary>
    public void Reset()
    {
        step=nominal;
        ClearWindow();
    }

    void ClearWindow() => samples=high=low=recovery=settling=0;

    /// <summary>Submit a completed sample once, tagged with the scale at submission.
    /// Returns true on a scale change. Retained worlds have no geometry cost sample
    /// and never vote for a larger surface. Ignore late samples and invalid timers.</summary>
    public bool Observe(int sampledPercent,in DirectTiming timing)
    {
        double total=timing.World+timing.Screen;
        if(sampledPercent!=Percent || !double.IsFinite(total) || timing.World<=0 ||
           timing.Screen<0 || !double.IsFinite(timing.Shadow) || timing.Shadow>timing.World ||
           timing.Shadow<0 && timing.Shadow!=-1)return false;
        if(settling!=0)
        {
            settling--;
            return false;
        }

        // The fixed-size shadow map and full-resolution output do not shrink
        // with the world. Avoid lowering detail for a mostly fixed workload.
        double variable=timing.World-Math.Max(timing.Shadow,0);
        if(total>budget*1.04 && variable>total*.15)high++;
        if(step>0)
        {
            double ratio=(double)steps[step-1]/Percent;
            double predicted=total+variable*(ratio*ratio-1);
            if(predicted<budget*.92)low++;
        }
        if(++samples<5)return false;

        // Four of five votes to reduce. Recovery needs three good windows
        // and enough projected headroom at the next higher resolution.
        recovery=low>=4?recovery+1:0;
        int next=step;
        if(high>=4 && step+1<steps.Length)next++;
        else if(recovery>=3)next--;
        samples=high=low=0;
        if(next==step)return false;
        step=next;
        ClearWindow();
        settling=2;
        return true;
    }
}
