using Forge.Telemetry;

namespace Forge;

internal static class TelemetryCommands
{
    internal static Metrics Selection(Args args) => args.Get("metrics") switch {
        "gameplay" => Metrics.Gameplay, "performance" => Metrics.Performance, "all" => Metrics.All,
        _ => throw new ArgumentException("Select --metrics gameplay, performance or all")
    };

#if !PLAYER
    internal static readonly string[] Help = [
        "telemetry review FILE_OR_DIRECTORY --metrics gameplay|performance|all",
        "telemetry export FILE_OR_DIRECTORY --metrics gameplay|performance|all --confirm DIGEST --output NEW.telemetry.json"
    ];

    static Report Aggregate(string path, Metrics selection)
    {
        if (!Directory.Exists(path)) return Report.ReadFile(path).Select(selection);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Expected a local directory without links");
        Report? total = null;
        int files = 0;
        // Only raw per-run reports. Exports in the same folder do not get counted twice.
        foreach (var file in Directory.EnumerateFiles(path, "*.run.telemetry.json"))
        {
            if (++files > 10000) throw new InvalidDataException("At most 10000 reports per batch");
            var report = Report.ReadFile(file).Select(selection);
            if (report.Sessions != 1) throw new InvalidDataException("Expected a single play session per input");
            total = total == null ? report : total.Merge(report);
        }
        return total ?? throw new InvalidDataException("No .run.telemetry.json files");
    }

    // No project, game code, environment-based adapter, network or session is opened.
    internal static object Execute(Args args)
    {
        bool review = args[1] == "review";
        if (review) args.Expect(3, "metrics");
        else if (args[1] == "export") args.Expect(3, "metrics", "output", "confirm");
        else throw new ArgumentException("Expected telemetry review or export");
        var selection = Selection(args);
        var report = Aggregate(Path.GetFullPath(args[2]), selection);
        byte[] bytes = report.Encode();
        string fingerprint = Wire.Digest(bytes);
        if (review) return new { preview = report, fingerprint, bytes = bytes.Length, saved = false, sent = false };
        if (args.Get("confirm") != fingerprint)
            throw new InvalidOperationException("Review this selection and confirm its current fingerprint");
        string path = Path.GetFullPath(args.Get("output") ?? throw new ArgumentException("Missing --output"));
        if (path.EndsWith(".run.telemetry.json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The .run.telemetry.json suffix is reserved for individual sessions");
        new FileSink(path).Write(report);
        return new { file = path, fingerprint, bytes = bytes.Length, saved = true, sent = false };
    }
#endif
}

#if PLAYER
internal sealed record PlayerMetrics(string Directory, Metrics Selection)
{
    internal Collector Start(Project project) => new(project.Id, project.Version, Selection);

    internal void Save(Collector collector)
    {
        if (!collector.Active) return;
        try
        {
            Diagnostics.CheckLocalFolder(Directory);
            string file = Path.Combine(Directory, "forge-" + Guid.NewGuid().ToString("N") + ".run.telemetry.json");
            collector.Finish(new FileSink(file));
        }
        catch (Exception)
        {
            // No fallback destination or retry. A failed metrics write cannot invalidate the game save.
            collector.Discard();
        }
    }
}
#endif
