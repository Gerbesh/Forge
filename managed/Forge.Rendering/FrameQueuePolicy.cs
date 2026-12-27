namespace Forge;

/// <summary>Decides when to stop submitting frames ahead of GPU completion.
/// Use one instance per window. While LimitQueue is set, pump input and poll
/// FrameRenderer.PollQueueIdle before updating the next scene.</summary>
public sealed class FrameQueuePolicy
{
    readonly double budget;
    int consecutive;
    public bool LimitQueue { get; private set; }

    public FrameQueuePolicy(double budgetMs = 1000d / 60)
    {
        if (!double.IsFinite(budgetMs) || budgetMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(budgetMs));
        budget = budgetMs;
    }

    /// <summary>Call once after each source frame. Pass LastPresentation.Acquire
    /// and the time spent pumping input for GPU completion before that frame.
    /// Both values are CPU wall times in milliseconds.</summary>
    public void Observe(double acquireMs, double pumpMs)
    {
        if (!double.IsFinite(acquireMs) || acquireMs < 0)
            throw new ArgumentOutOfRangeException(nameof(acquireMs));
        if (!double.IsFinite(pumpMs) || pumpMs < 0)
            throw new ArgumentOutOfRangeException(nameof(pumpMs));

        if (!LimitQueue)
        {
            // Ignore one brief stall, but react immediately to a full lost budget.
            consecutive = acquireMs >= budget * .5 ? consecutive + 1 : 0;
            if (acquireMs < budget && consecutive < 2) return;
        }
        else
        {
            // Acquisition gets cheap while throttled. Include the displaced wait
            // and require sustained headroom before restoring CPU/GPU overlap.
            consecutive = acquireMs + pumpMs < budget * .25 ? consecutive + 1 : 0;
            if (consecutive < 6) return;
        }
        LimitQueue = !LimitQueue;
        consecutive = 0;
    }
}
