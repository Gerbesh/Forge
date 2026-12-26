using System.Diagnostics;
using System.Text.Json;
namespace Forge;

internal static class Profile
{
    sealed record Scheduled(int At, Input Input);
    sealed record Scenario(int Ticks, Scheduled[] Commands);
    static object? Stats(List<double> values)
    {
        if (values.Count == 0) return null;
        values.Sort();
        return new { median = values[values.Count / 2], p95 = values[(int)Math.Ceiling(values.Count * .95) - 1], max = values[^1] };
    }
    internal static int SlowFrameLimit(Args a)
    {
        int keep = a.Int("slow-frames", 0);
        if (a.Has("slow-frames") && keep is < 1 or > 256)
            throw new ArgumentOutOfRangeException("slow-frames", "Expected 1..256 frames");
        return keep;
    }

    public static object Run(Project p, Session source, Args a)
    {
        int seconds = a.Int("duration", 2), w = a.Int("width", 1920), h = a.Int("height", 1080);
        if (seconds < 1 || seconds > 3600) throw new ArgumentException("Duration must be 1..3600 seconds");
        bool render = a.Has("render");
        var scenarioName = a.Get("scenario");
        var scenario = scenarioName == null ? null : JsonSerializer.Deserialize<Scenario>(
            File.ReadAllBytes(Path.Combine(p.Root, "scenarios", Check.Id(scenarioName) + ".json")), Wire.Json);
        if (scenario != null && (scenario.Ticks < 1 || scenario.Commands.Any(c => c.At < 0 || c.At >= scenario.Ticks))) throw new InvalidDataException("Invalid scenario");
        bool record = a.Has("record");
        int keep = SlowFrameLimit(a);
        FrameTimeline? trace = null;
        int frameLimit = a.Int("frames", 0);
        if (frameLimit < 0 || frameLimit > 10_000_000) throw new ArgumentOutOfRangeException("frames");
        long tick = scenario != null ? 0 : source.Game.Tick;
        View v = new() { Design = p.Design };
        bool inspect = a.Has("inspect");
        Session? history = null;
        IGame game = null!;
        int loops = 0, bytes = 0, index = 0;
        string? reference = null;
        void Start()
        {
            history?.Dispose();
            history = new Session(p.Create, p.Contract, "benchmark", p.Hz, p.Seed);
            if (scenario == null)
            {
                if (tick > 0) history.Advance(tick);
                history.Game.Restore(source.Game.Save());
            }
            game = history.Game;
            index = 0;
        }
        void Frame()
        {
            trace?.Mark(0);
            if (scenario != null)
            {
                if (index == scenario.Ticks)
                {
                    if (reference != null && reference != game.Hash()) throw new InvalidDataException("Different outcomes for identical inputs");
                    reference = game.Hash(); loops++;
                    if (record) bytes = System.Text.Encoding.UTF8.GetByteCount(history!.Dump().GetRawText());
                    Start();
                }
                foreach (var c in scenario.Commands) if (c.At == index)
                {
                    if (record) history!.Submit(c.Input); else game.Apply(c.Input);
                }
                if (record && index == scenario.Ticks / 2) history!.Snapshot("half");
                index++;
            }
            trace?.Mark(1);
            if (record) history!.Advance(1); else game.Step(game.Tick + 1);
            trace?.Mark(2);
            if (render)
            {
                v.Render(game, w, h, ids: inspect, depth: inspect);
                trace?.Mark(3);
            }
        }
        Start();
        if (render) for (int i = 0; i < 5; i++) Frame();
        Start();
        List<double> samples = [], gpu = [];
        if (keep > 0) trace = new FrameTimeline(["loop", "commandsAndReset", "simulation", "render"], keep);
        using var process = Process.GetCurrentProcess();
        var cpuStart = process.TotalProcessorTime;
        var initialBytes = Environment.WorkingSet;
        var watch = Stopwatch.StartNew(); long frames = 0;
        int batch = render || frameLimit > 0 || trace != null ? 1 : 128;
        trace?.Start();
        try
        {
            do
            {
                var t = Stopwatch.GetTimestamp();
                for (int j = 0; j < batch; j++) Frame();
                double elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds / batch;
                double deviceMs = render ? View.GPU : -1;
                if (trace != null) elapsed = trace.Finish(game.Tick, gpuWorldMs: deviceMs >= 0 ? deviceMs : null);
                frames += batch;
                if (samples.Count < 250000) samples.Add(elapsed);
                if (deviceMs >= 0 && gpu.Count < 250000) gpu.Add(deviceMs);
            } while (frameLimit > 0 ? frames < frameLimit : watch.Elapsed.TotalSeconds < seconds);
            watch.Stop();
            process.Refresh();
            var cpuTime = process.TotalProcessorTime - cpuStart;
            if (record && bytes == 0) bytes = System.Text.Encoding.UTF8.GetByteCount(history!.Dump().GetRawText());
            return new
            {
                project = p.Id,
                design = p.Design.Report,
                contract = p.Contract,
                mode = render ? "render" : "headless",
                inspect,
                record,
                scenario = scenarioName,
                loops,
                cycleHash = reference,
                width = render ? w : 0,
                height = render ? h : 0,
                device = render ? View.Device : null,
                camera = render ? game.Info.Camera : null,
                startTick = tick,
                steps = frames,
                elapsedSeconds = watch.Elapsed.TotalSeconds,
                fps = render ? frames / watch.Elapsed.TotalSeconds : (double?)null,
                stepsPerSecond = frames / watch.Elapsed.TotalSeconds,
                processCpuMsPerStep = cpuTime.TotalMilliseconds / frames,
                wallMs = Stats(samples),
                gpuMs = Stats(gpu),
                lastPassesMs = render ? View.Passes : null,
                streaming = v.Streaming,
                workingSetBytes = Environment.WorkingSet,
                initialWorkingSetBytes = initialBytes,
                peakWorkingSetBytes = process.PeakWorkingSet64,
                recordBytes = bytes,
                finalHash = game.Hash(),
                timeline = trace?.Report()
            };
        }
        finally { history?.Dispose(); }
    }
}
