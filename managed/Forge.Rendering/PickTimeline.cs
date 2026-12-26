using System.Diagnostics;

namespace Forge;

/// <summary>One viewport pick followed by a presentation. ToPresentMs starts just
/// before the ID lookup and includes it. QueueMs is an optional prior delay in
/// the event system, measured separately. No coordinates or object IDs are saved.</summary>
public readonly record struct PickTiming(long Frame, long? Tick, bool Hit, int? QueueMs,
    double LookupMs, double ToPresentMs, double WallMs);

/// <summary>Only the last pick before each presentation contributes to the means.
/// Slowest is bounded independently of the slowest whole frames.</summary>
public sealed record PickReport(long Presented, long Hits, long Superseded, long Unpresented,
    double? MeanLookupMs, double? MeanToPresentMs, PickTiming[] Slowest);

public sealed partial class FrameTimeline
{
    readonly record struct PendingPick(long Start, long End, bool Hit, int? QueueMs);
    PendingPick? pendingPick;
    long? presentedAt;
    readonly PickTiming[] picks;
    int pickCount, quickest;
    long presented, hits, superseded, unpresented, lookupTicks, responseTicks;

    /// <summary>Pass Stopwatch.GetTimestamp() values taken immediately around
    /// the ID lookup. Several clicks before one render share one output frame.
    /// Count earlier picks separately rather than inventing individual responses.</summary>
    public void RecordPick(long start, long end, bool hit, int? queueMs = null)
    {
        CheckThread();
        if (presentedAt.HasValue) throw new InvalidOperationException("Finish the presented frame first");
        if (start < begin || start < pendingPick?.End) throw new ArgumentOutOfRangeException(nameof(start));
        if (end < start || end > Stopwatch.GetTimestamp()) throw new ArgumentOutOfRangeException(nameof(end));
        if (queueMs < 0) throw new ArgumentOutOfRangeException(nameof(queueMs));
        if (pendingPick.HasValue) superseded++;
        pendingPick = new(start, end, hit, queueMs);
    }

    /// <summary>Mark the presentation phase immediately after the swap call
    /// returns. Returns true if this frame followed a pick. This does not measure
    /// scanout. Call Finish after any bookkeeping.</summary>
    public bool MarkPresented(int phase)
    {
        if (presentedAt.HasValue) throw new InvalidOperationException("Already presented");
        Mark(phase);
        presentedAt = last;
        return pendingPick.HasValue;
    }

    void DiscardPick()
    {
        if (pendingPick.HasValue) unpresented++;
        pendingPick = null;
        presentedAt = null;
    }

    void FinishPick(long? tick, double wallMs)
    {
        if (presentedAt is not long at)
        {
            DiscardPick();
            return;
        }
        var pick = pendingPick!.Value;
        pendingPick = null;
        long lookup = pick.End - pick.Start, response = at - pick.Start;
        presented++;
        if (pick.Hit) hits++;
        lookupTicks += lookup;
        responseTicks += response;
        var sample = new PickTiming(frames, tick, pick.Hit, pick.QueueMs, Ms(lookup), Ms(response), wallMs);
        if (pickCount == picks.Length && sample.ToPresentMs <= picks[quickest].ToPresentMs) return;
        picks[pickCount < picks.Length ? pickCount++ : quickest] = sample;
        if (pickCount != picks.Length) return;
        quickest = 0;
        for (int i = 1; i < pickCount; i++)
            if (picks[i].ToPresentMs <= picks[quickest].ToPresentMs) quickest = i;
    }

    PickReport? PickSnapshot()
    {
        if (presented == 0 && superseded == 0 && unpresented == 0) return null;
        return new(presented, hits, superseded, unpresented,
            presented == 0 ? null : Ms(lookupTicks) / presented,
            presented == 0 ? null : Ms(responseTicks) / presented,
            picks.Take(pickCount).OrderByDescending(p => p.ToPresentMs).ThenBy(p => p.Frame).ToArray());
    }
}
