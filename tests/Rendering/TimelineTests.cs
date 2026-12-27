using Forge;
using System.Diagnostics;

static class TimelineTests
{
    static void Check(bool success, string detail)
    {
        if (!success) throw new Exception("Frame timeline: " + detail);
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    static void CheckPicks()
    {
        var t = new FrameTimeline(["input","swap"], 1);
        Reject<InvalidOperationException>(() => t.RecordPick(0,0,false));
        t.Start();
        long first = Stopwatch.GetTimestamp();
        Reject<ArgumentOutOfRangeException>(() => t.RecordPick(first,first-1,true));
        Reject<ArgumentOutOfRangeException>(() => t.RecordPick(first,long.MaxValue,true));
        Reject<ArgumentOutOfRangeException>(() => t.RecordPick(first,first,true,-1));
        Task.Run(() => Reject<InvalidOperationException>(() => t.RecordPick(first,first,true))).GetAwaiter().GetResult();
        t.RecordPick(first,first,true,100);
        t.RestartInterval();
        Reject<ArgumentOutOfRangeException>(() => t.RecordPick(first,first,true));
        first = Stopwatch.GetTimestamp();
        t.RecordPick(first,first,false);
        t.Finish(null); // No presentation, for example a headless interval.
        var skipped = t.Report().Picks;
        Check(skipped is { Presented: 0, Unpresented: 2, MeanToPresentMs: null, MeanLookupMs: null }
            && skipped.Slowest.Length == 0, "discarded picks");
        first = Stopwatch.GetTimestamp();
        t.RecordPick(first,first,false,5);
        long start = Stopwatch.GetTimestamp();
        t.RecordPick(start,Stopwatch.GetTimestamp(),true,12);
        t.Mark(0);
        Thread.Sleep(8);
        t.MarkPresented(1);
        Reject<InvalidOperationException>(() => t.MarkPresented(1));
        Reject<InvalidOperationException>(() => t.RecordPick(start,start,false));
        Thread.Sleep(4);
        t.Finish(17);
        var picked = t.Report().Picks!;
        var s = picked.Slowest.Single();
        Check(s is { Frame: 2, Tick: 17, Hit: true, QueueMs: 12 }
            && s.LookupMs <= s.ToPresentMs && s.ToPresentMs < s.WallMs &&
            picked.MeanToPresentMs == s.ToPresentMs && picked.MeanLookupMs == s.LookupMs,
            "presentation excludes bookkeeping and queue age");
        // Evict the full frame without relying on fixed scheduler delays.
        Thread.Sleep(TimeSpan.FromMilliseconds(Math.Ceiling(s.WallMs) + 2));
        t.Finish(18);
        var evicted = t.Report();
        Check(evicted.Picks.Slowest.Single() == s && evicted.Slowest.Single().Frame != s.Frame,
            "pick survives eviction of its frame");
        using var buffer = new StringWriter();
        t.WriteHtml(buffer,"picks");
        Check(buffer.ToString().Contains("\"queueMs\":12"), "pick data omitted from HTML");
        start = Stopwatch.GetTimestamp();
        t.RecordPick(start,start,false);
        t.MarkPresented(1);
        t.Finish(19);
        var all = t.Report().Picks;
        Check(all is { Presented: 2, Superseded: 1, Unpresented: 2, Hits: 1 }
            && all.MeanToPresentMs <= all.Slowest.Single().ToPresentMs
            && all.Slowest.Single().ToPresentMs >= s.ToPresentMs && picked.Presented == 1,
            "independent pick statistics");
    }

    static void CheckWork()
    {
        var trace = new FrameTimeline(["wait", "draw"], capacity: 4, budgetMs: .2);
        Reject<ArgumentOutOfRangeException>(() => trace.TrackWork(-1));
        Reject<ArgumentOutOfRangeException>(() => trace.TrackWork(2));
        trace.TrackWork(0);
        Reject<InvalidOperationException>(() => trace.TrackWork(1));
        trace.Start();
        Reject<InvalidOperationException>(() => trace.TrackWork());
        Check(trace.Report().Work is { Ranges.Length: 0, P95UpperMs: null }, "empty work report");
        // Mark only pacing and the boundary. Compute reference percentiles
        // independently from individual reports, including after compaction.
        var oracle = new List<double>();
        var fresh = new FrameTimeline(["wait", "draw"], capacity: 256, budgetMs: .2).TrackWork(0);
        fresh.Start();
        for (int i = 0; i < 253; i++)
        {
            if (i == 1) Thread.Sleep(9);
            fresh.Mark(0);
            if (i % 30 == 0) Thread.Sleep(12);
            else if (i % 5 == 0) Thread.Sleep(1);
            fresh.Mark(1);
            fresh.Finish(i);
        }
        var snapshot = fresh.Report();
        var ordered = snapshot.Slowest.OrderBy(r => r.Frame).ToArray();
        foreach (var r in ordered) oracle.Add(r.WallMs - r.PhasesMs["wait"]);
        var w = snapshot.Work;
        static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;
        Check(w.WaitPhase == "wait" && Near(w.WorkMs, oracle.Sum()) &&
            w.OverBudget == oracle.Count(t => t > .2) && w.Over33 == oracle.Count(t => t > 33) &&
            w.Over50 == oracle.Count(t => t > 50), "wait exclusion");
        foreach (var range in w.Ranges)
        {
            var a = ordered[(int)(range.First - 1)..(int)range.Last];
            var d = oracle.GetRange((int)range.First - 1, a.Length);
            Check(Near(range.WorkMs, d.Sum()) && Near(range.WallMs, a.Sum(r => r.WallMs))
                && Near(range.PeakMs, d.Max()) && Near(range.PeakMs, oracle[(int)range.PeakFrame - 1])
                && range.PeakTick == range.PeakFrame - 1 && range.OverBudget == d.Count(t => t > .2)
                && range.AllocatedBytes == a.Sum(r => r.AllocatedBytes)
                && Near(range.GcPauseMs, a.Sum(r => r.GcPauseMs)), "work range");
        }
        oracle.Sort();
        void Quantile(int percentile, double? upper)
        {
            var n = oracle[(oracle.Count * percentile + 99) / 100 - 1];
            double resolution = n <= 1 ? .001 : n <= 10 ? .01 : .1;
            Check(n > 1000 ? upper == null : upper >= n - 1e-6 && upper <= n + resolution + 1e-6, "quantile");
        }
        Quantile(50, w.P50UpperMs);
        Quantile(95, w.P95UpperMs);
        Quantile(99, w.P99UpperMs);
        var hot = new FrameTimeline(["draw"], 2).TrackWork();
        hot.Start();
        for (int i = 0; i < 128; i++) hot.Finish(i);
        var before = hot.Report();
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4097; i++) hot.Finish(i);
        Check(GC.GetAllocatedBytesForCurrentThread() == bytes, "work series allocation");
        var whole = hot.Report();
        var ranges = whole.Work.Ranges;
        Check(before.Work.Ranges.Length == 128 && before.Work.Ranges[^1].Last == 128
            && ranges.Length == 67 && ranges[0].First == 1 && ranges[^1].Last == 4225
            && Near(whole.Work.WorkMs, whole.ElapsedMs) && whole.Work.WaitPhase == null
            && whole.Work.OverBudget == whole.OverBudget && ranges.Sum(r => r.AllocatedBytes) == whole.AllocatedBytes
            && Near(ranges.Sum(r => r.WallMs), whole.ElapsedMs), "bounded multi-level compaction");
        for (int i = 1; i < ranges.Length; i++)
            Check(ranges[i].First == ranges[i-1].Last + 1 &&
                Near(ranges[i].StartMs, ranges[i-1].StartMs + ranges[i-1].WallMs), "coverage");
    }

    static void CheckQueue()
    {
        Reject<ArgumentOutOfRangeException>(() => new FrameQueuePolicy(double.NaN));
        var queue = new FrameQueuePolicy(16);
        Reject<ArgumentOutOfRangeException>(() => queue.Observe(-1, 0));
        Reject<ArgumentOutOfRangeException>(() => queue.Observe(0, double.PositiveInfinity));
        foreach (int acquire in new[] { 8, 2, 15 }) queue.Observe(acquire, 0);
        Check(!queue.LimitQueue, "isolated stall");
        queue.Observe(8, 0);
        Check(queue.LimitQueue, "sustained acquisition stalls");
        for (int i = 0; i < 15; i++) queue.Observe(0, 20);
        for (int i = 0; i < 5; i++) queue.Observe(1, 1);
        Check(queue.LimitQueue, "displaced wait released the queue early");
        queue.Observe(1, 1);
        Check(!queue.LimitQueue, "overlap not restored");
        queue.Observe(16, 0);
        Check(queue.LimitQueue, "full budget lost");
    }

    static void CheckCadence()
    {
        var c=new FrameCadence(TimeSpan.FromMilliseconds(8));
        long frequency=Stopwatch.Frequency;
        long first=2*frequency;
        long delay=(long)Math.Round(.008*frequency);
        foreach (int fps in new[] { 24, 60, 120, 144, 240 })
        {
            c.Reset();
            long period=frequency/fps;
            long lead=Math.Min(delay,period/2);
            Check(c.Remaining(fps,first)==TimeSpan.Zero, "Initial deadline");
            for (int i=0;i<fps*10;i++)
            {
                long ideal=first+i*frequency/fps;
                long actual=ideal+(i==0 ? 0 : period/10);
                Check(c.Remaining(fps,actual)==TimeSpan.Zero,"Due frame postponed");
                Check(c.StartFrame(fps,actual)==ideal+lead,"Late timer shifted presentation phase");
                long next=first+(i+1)*frequency/fps;
                var wait=c.Remaining(fps,actual);
                Check(wait>TimeSpan.Zero && wait==c.Remaining(fps,actual) &&
                    c.Remaining(fps,next-1)>TimeSpan.Zero && c.Remaining(fps,next)==TimeSpan.Zero,
                    "Repeated poll, rounding or clock drift");
            }
        }
        long late=first+30*frequency;
        Check(c.StartFrame(240,late)==late+frequency/240/2 &&
            c.Remaining(240,late+frequency/480)>TimeSpan.Zero,"Burst after a stall");
        Check(c.Remaining(60,late)==TimeSpan.Zero && c.StartFrame(60,late)==late+delay,"Rate change");
        Check(c.StartFrame(0,late)==0 && c.Remaining(60,late)==TimeSpan.Zero,"Uncapped state");
        Check(new FrameCadence().StartFrame(60,first)==0,"Implicit presentation delay");
        Reject<ArgumentOutOfRangeException>(()=>new FrameCadence(TimeSpan.FromMilliseconds(9)));
        Reject<ArgumentOutOfRangeException>(()=>c.StartFrame(-1,first));
        Reject<ArgumentOutOfRangeException>(()=>c.Remaining(1001,first));
        Reject<ArgumentOutOfRangeException>(()=>c.StartFrame(60,long.MaxValue));
    }

    public static void Run()
    {
        CheckCadence();
        CheckQueue();
        Reject<ArgumentException>(() => new FrameTimeline(["x","x"]));
        Reject<ArgumentOutOfRangeException>(() => new FrameTimeline(["x"], 0));
        Reject<ArgumentOutOfRangeException>(() => new FrameTimeline(["x"], 257));
        Reject<ArgumentOutOfRangeException>(() => new FrameTimeline(["x"], budgetMs: double.NaN));
        string[] labels = ["cpu", "display"];
        var trace = new FrameTimeline(labels, 3, .01);
        labels[0] = "changed";
        Reject<InvalidOperationException>(() => trace.Mark(0));
        trace.Start();
        Reject<InvalidOperationException>(trace.Start);
        Reject<ArgumentOutOfRangeException>(() => trace.Mark(-1));
        Reject<ArgumentOutOfRangeException>(() => trace.Mark(2));
        Reject<ArgumentOutOfRangeException>(() => trace.Finish(0, true, .001));
        Reject<ArgumentOutOfRangeException>(() => trace.Finish(0, gpuWorldMs: double.NaN));
        Task.Run(() => Reject<InvalidOperationException>(() => trace.Mark(0))).GetAwaiter().GetResult();

        double[] durations = new double[8];
        for (int i = 0; i < durations.Length; i++)
        {
            trace.Mark(0);
            if (i == 6) Thread.Sleep(55);
            trace.Mark(0);
            trace.Mark(1);
            durations[i] = trace.Finish(100 + i, reused: i % 2 == 0);
        }
        var report = trace.Report();
        Check(report.Frames == 8 && report.Slowest.Length == 3 && report.Over50 >= 1, "counts");
        Check(report.Over33 == durations.Count(v => v > 33) && report.OverBudget == durations.Count(v => v > .01), "thresholds");
        Check(durations.OrderDescending().Take(3).SequenceEqual(report.Slowest.Select(f => f.WallMs)), "retained slowest");
        Check(Math.Abs(report.ElapsedMs - durations.Sum()) < 1e-6 &&
            Math.Abs(report.PhasesMs.Values.Sum() + report.UnmarkedMs - report.ElapsedMs) < 1e-6,
            "non-contiguous intervals");
        Reject<ArgumentOutOfRangeException>(() => trace.AttachGpu(9, default));
        foreach (var row in report.Slowest)
        {
            Check(row.Frame + 99 == row.Tick && row.WallMs == durations[row.Frame - 1], "frame identity");
            Check(row.PhasesMs.ContainsKey("cpu") &&
                Math.Abs(row.PhasesMs.Values.Sum() + row.UnmarkedMs - row.WallMs) < 1e-6, "phase accounting");
            Check(row.AllocatedBytes >= 0 && row.GcPauseMs >= 0 && row.JitMs >= 0, "runtime counters");
            var gpu = new DirectTiming() with { World = row.Reused == true ? -1 : 7, Screen = row.Frame };
            Check(trace.AttachGpu((ulong)row.Frame, gpu), "late result");
            Reject<ArgumentException>(() => trace.AttachGpu((ulong)row.Frame, gpu));
        }
        Check(Enumerable.Range(1,8).Where(i => !report.Slowest.Any(f => f.Frame == i))
            .All(i => !trace.AttachGpu((ulong)i, default)), "evicted ticket");
        Check(trace.Report().Slowest.All(f => f.GpuScreenMs == f.Frame &&
            (f.Reused == true ? f.GpuWorldMs == null : f.GpuWorldMs == 7)), "matched GPU");
        Check(report.Slowest.All(f => f.GpuScreenMs == null), "snapshot mutated");

        var pending = new FrameTimeline(["loop"], 1);
        pending.Start();
        pending.Finish(null, true);
        Reject<ArgumentException>(() => pending.AttachGpu(1, new DirectTiming() with { World = 2 }));
        Check(pending.AttachGpu(1, new DirectTiming() with { World = -1, Screen = .5 }), "retained ticket");
        Check(pending.Report().Slowest[0].Tick == null, "pending tick");

        const string unsafeName = "</script><script>1</script>";
        var session = new FrameTimeline(["loop", unsafeName], 2);
        Reject<InvalidOperationException>(session.RestartInterval);
        session.Start();
        Reject<InvalidOperationException>(() => session.WriteHtml(TextWriter.Null, "empty"));
        Task.Run(() => Reject<InvalidOperationException>(session.RestartInterval)).GetAwaiter().GetResult();
        session.RestartInterval();
        session.Mark(0);
        double first = session.Finish(1);
        GC.KeepAlive(new byte[131072]);
        Thread.Sleep(35);
        session.Mark(1);
        session.RestartInterval();
        Check(session.AttachGpu(1, new DirectTiming() with { World = 4, Screen = 2 }), "ticket across pause");
        session.Mark(0);
        double second = session.Finish(2);
        var resumed = session.Report();
        Check(resumed.Frames == 2 && resumed.PhasesMs[unsafeName] == 0 &&
            Math.Abs(resumed.ElapsedMs - first - second) < 1e-6 &&
            resumed.Slowest.Single(r => r.Frame == 2).StartMs == first &&
            resumed.AllocatedBytes == resumed.Slowest.Sum(r => r.AllocatedBytes) &&
            resumed.Slowest.Single(r => r.Frame == 1).GpuWorldMs == 4, "paused interval");
        using var buffer = new StringWriter();
        session.WriteHtml(buffer, unsafeName);
        string html = buffer.ToString();
        Check(!html.Contains(unsafeName) && !html.Contains("{{TIMELINES}}"), "escaped content");
        const string marker = "<script type=\"application/json\" id=\"source\">";
        int at = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        using var json = System.Text.Json.JsonDocument.Parse(html[at..html.IndexOf("</script>", at, StringComparison.Ordinal)]);
        var item = json.RootElement[0];
        Check(item.GetProperty("name").GetString() == unsafeName &&
            item.GetProperty("trace").GetProperty("phasesMs").GetProperty(unsafeName).GetDouble() == 0 &&
            item.GetProperty("trace").GetProperty("frames").GetInt32() == 2, "embedded session");

        Check(report.Picks == null, "synthetic input");
        CheckPicks();
        CheckWork();
        var hot = new FrameTimeline(["loop"], 1);
        hot.Start();
        for (int i = 0; i < 128; i++) { hot.Mark(0); hot.Finish(i); }
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) { hot.Mark(0); hot.Finish(i); }
        Check(GC.GetAllocatedBytesForCurrentThread() == bytes, "per-frame allocation");
        void Pick()
        {
            long start = Stopwatch.GetTimestamp();
            hot.RecordPick(start,Stopwatch.GetTimestamp(),false);
            hot.MarkPresented(0);
            hot.Finish(null);
        }
        for (int i=0; i<128; i++) Pick();
        bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i=0; i<1000; i++) Pick();
        Check(GC.GetAllocatedBytesForCurrentThread()==bytes, "per-pick allocation");
        var picks = hot.Report().Picks;
        Check(picks.Presented==1128 && picks.Hits==0 && picks.Slowest.Single().QueueMs==null,
            "unavailable queue age and bounded retention");
        Console.WriteLine("Frame timeline: phases, thresholds, bounded frame, work and pick retention, GPU tickets, resume, embedded HTML and zero hot-loop allocations passed");
    }
}
