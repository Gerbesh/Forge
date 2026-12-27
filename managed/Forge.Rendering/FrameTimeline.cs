using System.Diagnostics;
using System.Runtime;
using System.Text.Json;

namespace Forge;

/// <summary>Wall time, including time spent waiting. Runtime counters can overlap phases.
/// Allocations and JIT time belong to this thread. GC pauses and counts are process-wide.</summary>
public sealed record SlowFrame(
    long Frame, long? Tick, double StartMs, double WallMs,
    Dictionary<string, double> PhasesMs, double UnmarkedMs,
    long AllocatedBytes, double GcPauseMs, int Gen0, int Gen1, int Gen2, double JitMs,
    bool? Reused, double? GpuWorldMs, double? GpuScreenMs)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? PresentationMs { get; init; }
}

public sealed record FrameTimelineReport(
    long Frames, double ElapsedMs, double BudgetMs, long OverBudget, long Over33, long Over50,
    Dictionary<string, double> PhasesMs, double UnmarkedMs,
    long AllocatedBytes, double GcPauseMs, double JitMs, SlowFrame[] Slowest)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PickReport? Picks { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkReport? Work { get; init; }
}

/// <summary>Bounded profiler for one frame loop. No per-frame allocations, I/O or GPU waits.
/// Call Start once. Each Finish ends one interval and immediately begins the next.
/// Take the report outside the measured interval.</summary>
public sealed partial class FrameTimeline
{
    readonly record struct Counts(long Bytes, long Paused, int Gen0, int Gen1, int Gen2, long Jit)
    {
        public static Counts Read() => new(GC.GetAllocatedBytesForCurrentThread(),
            GC.GetTotalPauseDuration().Ticks, GC.CollectionCount(0), GC.CollectionCount(1),
            GC.CollectionCount(2), JitInfo.GetCompilationTime(currentThread: true).Ticks);
    }

    struct Entry
    {
        public long Frame, Start, Duration, Remaining;
        public long? Tick;
        public Counts Before, After;
        public bool? Reused;
        public double? World, Screen;
        public (PresentationTiming Cost, double Poll)? Presentation;
    }

    (PresentationTiming Cost, double Poll)? presentation;

    /// <summary>Record CPU presentation work inside the current frame. The optional
    /// poll duration covers retrieval and requests of asynchronous GPU timestamps.</summary>
    public void RecordPresentation(FrameRenderer renderer, double pollMs = 0)
    {
        CheckThread();
        if (presentation.HasValue) throw new InvalidOperationException("Already recorded a presentation");
        if (!double.IsFinite(pollMs) || pollMs < 0) throw new ArgumentOutOfRangeException(nameof(pollMs));
        presentation = (renderer.LastPresentation ?? throw new InvalidOperationException("Missing presentation timing"), pollMs);
    }

    static Dictionary<string, double> Breakdown(PresentationTiming c, double poll) => new()
    {
        ["GpuPoll"] = poll, ["Lock"] = c.Lock, ["Setup"] = c.Setup, ["Surface"] = c.Surface,
        ["Resources"] = c.Resources, ["SlotWait"] = c.SlotWait, ["Handoff"] = c.Handoff,
        ["Native"] = c.Native, ["Temporal"] = c.Temporal, ["Compose"] = c.Compose,
        ["Acquire"] = c.Acquire, ["Submit"] = c.Submit, ["Pace"] = c.Pace, ["Present"] = c.Present
    };

    readonly string[] names;
    readonly long[] phases, totals, saved;
    readonly Entry[] entries;
    readonly double budgetMs;
    int owner, used, shortest;
    long elapsed, begin, last, frames, overBudget, over33, over50, unmarked;
    long allocated, paused, jit;
    Counts previous;

    public FrameTimeline(string[] phaseNames, int capacity = 32, double budgetMs = 1000d / 60)
    {
        ArgumentNullException.ThrowIfNull(phaseNames);
        if (phaseNames.Length is < 1 or > 64 || phaseNames.Any(string.IsNullOrWhiteSpace) ||
            phaseNames.Distinct(StringComparer.Ordinal).Count() != phaseNames.Length)
            throw new ArgumentException("Expected 1..64 distinct phase names", nameof(phaseNames));
        if (capacity is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (!double.IsFinite(budgetMs) || budgetMs <= 0) throw new ArgumentOutOfRangeException(nameof(budgetMs));
        this.budgetMs = budgetMs;
        names = (string[])phaseNames.Clone();
        phases = new long[names.Length];
        totals = new long[names.Length];
        saved = new long[names.Length * capacity];
        entries = new Entry[capacity];
        picks = new PickTiming[capacity];
    }

    static double Ms(long ticks) => ticks * (1000d / Stopwatch.Frequency);
    static double RuntimeMs(long ticks) => ticks / (double)TimeSpan.TicksPerMillisecond;

    public void Start()
    {
        if (owner != 0) throw new InvalidOperationException("Timeline already started");
        owner = Environment.CurrentManagedThreadId;
        RestartInterval();
    }

    /// <summary>Call once on resume, before marking the first new frame. Discards
    /// just the unfinished interval (including its runtime counters). Frame numbers,
    /// completed durations and pending GPU tickets remain valid.</summary>
    public void RestartInterval()
    {
        CheckThread();
        DiscardPick();
        presentation = null;
        Array.Clear(phases);
        previous = Counts.Read();
        begin = last = Stopwatch.GetTimestamp();
    }

    void CheckThread()
    {
        if (owner != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Start and use the timeline on one thread");
    }

    /// <summary>Attribute time since the previous mark or boundary to this phase.
    /// The same phase may occur several times within a frame.</summary>
    public void Mark(int phase)
    {
        CheckThread();
        if ((uint)phase >= (uint)names.Length) throw new ArgumentOutOfRangeException(nameof(phase));
        long now = Stopwatch.GetTimestamp();
        phases[phase] += now - last;
        last = now;
    }

    /// <summary>Ends a frame, returning its duration in milliseconds. Use a one-based
    /// frame number as the ticket for a subsequent asynchronous AttachGpu.
    /// Pass null for tick when reading it would block an in-flight simulation.</summary>
    public double Finish(long? tick, bool? reused = null, double? gpuWorldMs = null)
    {
        CheckThread();
        if (gpuWorldMs is double gpu && (!double.IsFinite(gpu) || gpu < 0 || reused == true))
            throw new ArgumentOutOfRangeException(nameof(gpuWorldMs));
        var after = Counts.Read();
        long now = Stopwatch.GetTimestamp(), ticks = now - begin;
        double ms = Ms(ticks);
        frames++;
        work?.Add(this, ticks, tick, after);
        if (pendingPick.HasValue) FinishPick(tick, ms);
        presentedAt = null;
        if (ms > budgetMs) overBudget++;
        if (ms > 33) over33++;
        if (ms > 50) over50++;
        unmarked += now - last;
        if (used < entries.Length || ticks > entries[shortest].Duration)
        {
            int index = used < entries.Length ? used++ : shortest;
            entries[index] = new Entry
            {
                Frame = frames, Tick = tick, Start = elapsed, Duration = ticks,
                Before = previous, After = after, Remaining = now - last,
                Reused = reused, World = gpuWorldMs, Presentation = presentation
            };
            phases.CopyTo(saved, index * names.Length);
            if (used == entries.Length)
            {
                shortest = 0;
                for (int i = 1; i < used; i++)
                    if (entries[i].Duration < entries[shortest].Duration) shortest = i;
            }
        }
        presentation = null;
        for (int i = 0; i < phases.Length; i++)
        {
            totals[i] += phases[i];
            phases[i] = 0;
        }
        elapsed += ticks;
        allocated += after.Bytes - previous.Bytes;
        paused += after.Paused - previous.Paused;
        jit += after.Jit - previous.Jit;
        begin = last = now;
        previous = after;
        return ms;
    }

    /// <summary>Attach a completed direct timing to its exact frame. Returns false
    /// for samples outside the retained set. Never assign a late result to another frame.</summary>
    public bool AttachGpu(ulong ticket, DirectTiming timing)
    {
        CheckThread();
        if (ticket == 0 || ticket > (ulong)frames) throw new ArgumentOutOfRangeException(nameof(ticket));
        for (int i = 0; i < used; i++)
        {
            ref Entry row = ref entries[i];
            if (row.Frame != (long)ticket) continue;
            if (row.Screen.HasValue || row.World.HasValue || !double.IsFinite(timing.Screen) ||
                timing.Screen < 0 || !double.IsFinite(timing.World) ||
                (timing.World < 0 && timing.World != -1) ||
                (row.Reused.HasValue && row.Reused.Value != (timing.World < 0)))
                throw new ArgumentException("Inconsistent or duplicate GPU sample", nameof(timing));
            row.World = timing.World < 0 ? null : timing.World;
            row.Screen = timing.Screen;
            return true;
        }
        return false;
    }

    Dictionary<string, double> Breakdown(long[] data, int offset)
    {
        Dictionary<string, double> result = new(names.Length);
        for (int i = 0; i < names.Length; i++) result.Add(names[i], Ms(data[offset + i]));
        return result;
    }

    /// <summary>Write an interactive offline report after measuring. The caller owns
    /// the destination. No network, player assets or external scripts are needed.</summary>
    public void WriteHtml(TextWriter output, string name)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        CheckThread();
        if (frames == 0) throw new InvalidOperationException("No completed frames");
        using var source = typeof(FrameTimeline).Assembly.GetManifestResourceStream("Forge.Rendering.timeline.html")
            ?? throw new InvalidOperationException("Missing timeline template");
        using var reader = new StreamReader(source);
        // Keep default HTML escaping for user-defined titles and phase labels.
        var payload = JsonSerializer.Serialize(new[] { new { name, trace = Report() } }, JsonSerializerOptions.Web);
        output.Write(reader.ReadToEnd().Replace("{{TIMELINES}}", payload, StringComparison.Ordinal));
    }

    public FrameTimelineReport Report()
    {
        CheckThread();
        var rows = new SlowFrame[used];
        for (int i = 0; i < used; i++)
        {
            ref Entry e = ref entries[i];
            var a = e.Before;
            var b = e.After;
            rows[i] = new(e.Frame, e.Tick, Ms(e.Start), Ms(e.Duration), Breakdown(saved, i * names.Length),
                Ms(e.Remaining), b.Bytes - a.Bytes, RuntimeMs(b.Paused - a.Paused), b.Gen0 - a.Gen0,
                b.Gen1 - a.Gen1, b.Gen2 - a.Gen2, RuntimeMs(b.Jit - a.Jit), e.Reused, e.World, e.Screen)
            { PresentationMs = e.Presentation is { } p ? Breakdown(p.Cost, p.Poll) : null };
        }
        return new(frames, Ms(elapsed), budgetMs, overBudget, over33, over50,
            Breakdown(totals, 0), Ms(unmarked), allocated, RuntimeMs(paused), RuntimeMs(jit),
            rows.OrderByDescending(row => row.WallMs).ThenBy(row => row.Frame).ToArray())
        { Picks = PickSnapshot(), Work = work?.Snapshot(this) };
    }
}
