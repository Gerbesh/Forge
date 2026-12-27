using System.Diagnostics;

namespace Forge;

/// <summary>Absolute source-frame deadlines in Stopwatch ticks. Call Remaining
/// before input and StartFrame exactly once for each frame that actually starts.
/// Keep measuring simulation deltas from real timestamps, not the deadlines.</summary>
public sealed class FrameCadence
{
    readonly long lead;
    int rate, fraction;
    long next;

    /// <summary>Optional offset from the scheduled start to the desired Present
    /// call. Limited to 8 ms and half a period. Zero disables the extra wait.</summary>
    public FrameCadence(TimeSpan presentLead=default)
    {
        if (presentLead<TimeSpan.Zero || presentLead>TimeSpan.FromMilliseconds(8))
            throw new ArgumentOutOfRangeException(nameof(presentLead));
        lead=(long)Math.Round(presentLead.TotalSeconds*Stopwatch.Frequency);
    }

    /// <summary>Discard the previous phase on resume or a clock discontinuity.</summary>
    public void Reset() => (rate,fraction,next)=(0,0,0);

    static void Check(int fps,long now)
    {
        if ((uint)fps>1000) throw new ArgumentOutOfRangeException(nameof(fps));
        if (now<0 || now>long.MaxValue-Stopwatch.Frequency)
            throw new ArgumentOutOfRangeException(nameof(now));
    }

    /// <summary>Time left before the next start. Zero when uncapped, on a
    /// rate change, or when due. Polling does not consume a frame.</summary>
    public TimeSpan Remaining(int fps,long now)
    {
        Check(fps,now);
        if (fps==0 || fps!=rate || now>=next) return TimeSpan.Zero;
        return TimeSpan.FromTicks((long)Math.Ceiling((next-now)*
            ((double)TimeSpan.TicksPerSecond/Stopwatch.Frequency)));
    }

    /// <summary>Advance the cadence. Returns an optional absolute presentation
    /// timestamp, or zero. A stall cannot build up a backlog of catch-up frames.</summary>
    public long StartFrame(int fps,long now)
    {
        Check(fps,now);
        if (fps==0) { Reset(); return 0; }
        long period=Stopwatch.Frequency/fps;
        // Correct small timer overshoots against the original phase. After a
        // missed deadline never compress the following period by more than 25%.
        if (fps!=rate || now<next || now-next>period/4)
        {
            rate=fps;
            next=now;
            fraction=0;
        }
        long start=next;
        next+=period;
        fraction+=(int)(Stopwatch.Frequency%fps);
        if (fraction>=fps) { next++; fraction-=fps; }
        return lead==0 ? 0 : start+Math.Min(lead,period/2);
    }
}
