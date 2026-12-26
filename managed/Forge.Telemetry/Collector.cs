namespace Forge.Telemetry;

/// <summary>One writer per play session. No callbacks or heap allocations during observation.</summary>
public sealed class Collector
{
    readonly string game, version;
    Metrics selection;
    long steps, accepted, rejected, restarts;
    readonly long[] stepBins = new long[8], renderBins = new long[8];

    public Collector(string game, string version, Metrics selection = Metrics.None)
    {
        Report.Identity(game, version);
        if ((selection & ~Metrics.All) != 0) throw new ArgumentOutOfRangeException(nameof(selection));
        this.game = game;
        this.version = version;
        this.selection = selection;
    }

    public bool Active => selection != Metrics.None;
    public bool Timing => (selection & Metrics.Performance) != 0;
    bool Playing => (selection & Metrics.Gameplay) != 0;

    static int Bin(TimeSpan span) => span.Ticks switch {
        < 0 => throw new ArgumentOutOfRangeException(nameof(span)),
        < TimeSpan.TicksPerMillisecond => 0,
        < 4 * TimeSpan.TicksPerMillisecond => 1,
        < 8 * TimeSpan.TicksPerMillisecond => 2,
        < 16 * TimeSpan.TicksPerMillisecond => 3,
        < 33 * TimeSpan.TicksPerMillisecond => 4,
        < 50 * TimeSpan.TicksPerMillisecond => 5,
        < 100 * TimeSpan.TicksPerMillisecond => 6,
        _ => 7
    };

    public void Step(TimeSpan elapsed)
    {
        if (Timing) stepBins[Bin(elapsed)]++;
        if (Playing) steps++;
    }

    public void Render(TimeSpan elapsed)
    {
        if (Timing) renderBins[Bin(elapsed)]++;
    }

    public void Command(bool success)
    {
        if (!Playing) return;
        if (success) accepted++; else rejected++;
    }

    public void Restart()
    {
        if (Playing) restarts++;
    }

    public void Discard()
    {
        selection = Metrics.None;
        steps = accepted = rejected = restarts = 0;
        Array.Clear(stepBins);
        Array.Clear(renderBins);
    }

    /// <summary>At most one delivery. Discard before invoking user code, even if the sink fails.</summary>
    public bool Finish(ITelemetrySink sink)
    {
        if (!Active) return false;
        static Histogram Snapshot(long[] b) => new(b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7]);
        Report report = new(1, game, version, 1,
            Playing ? new Gameplay(steps, accepted, rejected, restarts) : null,
            Timing ? new Performance(Snapshot(stepBins), Snapshot(renderBins)) : null);
        Discard();
        report.Validate();
        sink.Write(report);
        return true;
    }
}
