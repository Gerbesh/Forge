using Forge;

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

    public static void Run()
    {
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

        var hot = new FrameTimeline(["loop"], 1);
        hot.Start();
        for (int i = 0; i < 128; i++) { hot.Mark(0); hot.Finish(i); }
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) { hot.Mark(0); hot.Finish(i); }
        Check(GC.GetAllocatedBytesForCurrentThread() == bytes, "per-frame allocation");
        Console.WriteLine("Frame timeline: phase totals, thresholds, thread affinity, bounded retention, GPU tickets, resume, embedded HTML and zero hot-loop allocations passed");
    }
}
