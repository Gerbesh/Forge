namespace Forge;

/// <summary>A contiguous range of completed frames. All times and allocations are
/// totals for the range except PeakMs, the largest single non-wait interval.</summary>
public sealed record WorkRange(long First, long Last, double StartMs, double WallMs,
    double WorkMs, double PeakMs, long PeakFrame, long? PeakTick,
    long OverBudget, long AllocatedBytes, double GcPauseMs);

/// <summary>Wall time outside the designated pacing phase. This still includes
/// blocking work such as uploads and presentation. Percentiles use upper edges
/// with 1 to 100 microsecond precision and are null above 1000 ms or before the first frame.</summary>
public sealed record WorkReport(string? WaitPhase, double WorkMs, long OverBudget,
    long Over33, long Over50, double? P50UpperMs, double? P95UpperMs, double? P99UpperMs,
    WorkRange[] Ranges);

public sealed partial class FrameTimeline
{
    WorkSeries? work;

    /// <summary>Enable full-run, bounded work statistics before Start. Pass
    /// the index of the phase used for deliberate waiting, or null to measure
    /// complete intervals. Existing wall-time statistics are unaffected.</summary>
    public FrameTimeline TrackWork(int? waitPhase = null)
    {
        if (owner != 0 || work != null)
            throw new InvalidOperationException("Configure work tracking once before Start");
        if (waitPhase < 0 || waitPhase >= names.Length)
            throw new ArgumentOutOfRangeException(nameof(waitPhase));
        work = new WorkSeries(waitPhase);
        return this;
    }

    sealed class WorkSeries(int? waitPhase)
    {
        struct Range
        {
            public long First, Last, Start, Wall, Work, Peak, PeakFrame, OverBudget, Bytes, Paused;
            public long? PeakTick;

            public void Add(in Range next)
            {
                if (Last == 0) { this = next; return; }
                Last = next.Last;
                Wall += next.Wall;
                Work += next.Work;
                OverBudget += next.OverBudget;
                Bytes += next.Bytes;
                Paused += next.Paused;
                if (next.Peak > Peak)
                {
                    Peak = next.Peak;
                    PeakFrame = next.PeakFrame;
                    PeakTick = next.PeakTick;
                }
            }

            public readonly WorkRange Snapshot() => new(First, Last, Ms(Start), Ms(Wall), Ms(Work),
                Ms(Peak), PeakFrame, PeakTick, OverBudget, Bytes, RuntimeMs(Paused));
        }

        // Adjacent pairs are merged in place. The last range alone may be
        // partial. A long run keeps the start and the end at equal resolution.
        readonly Range[] ranges = new Range[128];
        // Keep sub-millisecond simulations useful without allocating one
        // million counters. Bin 1000 ends at 1 ms and 1900 at 10 ms.
        readonly long[] bins = new long[11801];
        static int Bin(double ms) => ms <= 1 ? (int)Math.Ceiling(ms * 1000)
            : ms <= 10 ? 900 + (int)Math.Ceiling(ms * 100)
            : 1800 + (int)Math.Ceiling(ms * 10);
        static double Edge(int bin) => bin <= 1000 ? bin / 1000d
            : bin <= 1900 ? (bin - 900) / 100d : (bin - 1800) / 10d;
        long width = 1, total, overBudget, over33, over50;
        int count;

        internal void Add(FrameTimeline trace, long wall, long? tick, Counts after)
        {
            long duration = wall - (waitPhase is int index ? trace.phases[index] : 0);
            double ms = Ms(duration);
            total += duration;
            if (ms > trace.budgetMs) overBudget++;
            if (ms > 33) over33++;
            if (ms > 50) over50++;
            if (ms <= 1000) bins[Bin(ms)]++;

            long frame = trace.frames;
            if ((frame - 1) % width == 0)
            {
                if (count == ranges.Length)
                {
                    count /= 2;
                    for (int i = 0; i < count; i++)
                    {
                        ranges[i] = ranges[2 * i];
                        ranges[i].Add(ranges[2 * i + 1]);
                    }
                    width *= 2;
                }
                ranges[count++] = default;
            }

            ranges[count - 1].Add(new Range
            {
                First = frame, Last = frame, Start = trace.elapsed, Wall = wall,
                Work = duration, Peak = duration, PeakFrame = frame, PeakTick = tick,
                OverBudget = ms > trace.budgetMs ? 1 : 0,
                Bytes = after.Bytes - trace.previous.Bytes,
                Paused = after.Paused - trace.previous.Paused
            });
        }

        double? Upper(long frames, int percentile)
        {
            if (frames == 0) return null;
            long rank = (frames * percentile + 99) / 100;
            for (int i = 0; i < bins.Length; i++)
            {
                rank -= bins[i];
                if (rank <= 0) return Edge(i);
            }
            return null;
        }

        internal WorkReport Snapshot(FrameTimeline trace)
        {
            var result = new WorkRange[count];
            for (int i = 0; i < count; i++) result[i] = ranges[i].Snapshot();
            return new(waitPhase is int index ? trace.names[index] : null, Ms(total),
                overBudget, over33, over50, Upper(trace.frames, 50), Upper(trace.frames, 95),
                Upper(trace.frames, 99), result);
        }
    }
}
