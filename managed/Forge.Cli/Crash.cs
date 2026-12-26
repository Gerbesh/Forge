using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Forge;

internal static partial class Diagnostics
{
    internal static bool IsLocalReport(string path)
    {
        string name = Path.GetFileName(path);
        return name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".dmp.part", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".crash.json", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".telemetry.json", StringComparison.OrdinalIgnoreCase) ||
               ((name.Contains(".crash.json.", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains(".telemetry.json.", StringComparison.OrdinalIgnoreCase)) &&
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    // Do not serialize exception text, Data, stack strings, object snapshots or paths.
    // The local native dump is never referenced by this schema or opened by support.
    sealed record Fault(string Category, string Site, int? GameMethod, int? IlOffset);
    sealed record Crash(int Schema, string Phase, Fault Fault, string? Version, int? Seed,
                        Packet? Recording, Event? Attempt);
    const int CrashBytes = 2 * 1024 * 1024, CrashEvents = 4096;
    const long CrashTicks = 1_000_000;

    static Fault DescribeFault(Exception error, out string? localMethod)
    {
        var cause = error.GetBaseException();
        var category = cause switch {
            NullReferenceException => "null", IndexOutOfRangeException => "index",
            InvalidOperationException => "operation", ArgumentException => "argument",
            ArithmeticException => "arithmetic", InvalidDataException => "data",
            IOException => "io", NotSupportedException => "unsupported", _ => "other"
        };
        var frames = new StackTrace(cause, false).GetFrames();
        var game = frames.FirstOrDefault(f => f.GetMethod()?.Module.Assembly.GetName().Name == "Game");
        var method = (game ?? frames.FirstOrDefault())?.GetMethod();
        localMethod = game == null ? null : $"{method?.DeclaringType?.FullName}.{method?.Name}";
        string site = Wire.Digest(Encoding.UTF8.GetBytes($"{cause.GetType().FullName}|{method?.DeclaringType?.FullName}|{method?.Name}"));
        return new(category, site, game?.GetMethod()?.MetadataToken, game?.GetILOffset());
    }

#if !PLAYER
    internal static readonly string[] CrashHelp = [
        "support crash review REPORT [--inputs]",
        "support crash export REPORT [--inputs] --confirm DIGEST --output NEW_FILE",
        "support crash replay REPORT [--project PATH]"
    ];

    static Crash ReadCrash(string path)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected a JSON report");
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > CrashBytes) throw new InvalidDataException("Invalid crash report size");
        var item = JsonSerializer.Deserialize<Crash>(stream, CrashFormat);
        if (item is not { Schema: 1, Fault: { } fault } ||
            item.Phase is not ("startup" or "player" or "background" or "step" or "command") ||
            !Digest(fault.Site) || fault.Category is not ("null" or "index" or "operation" or "argument"
                or "arithmetic" or "data" or "io" or "unsupported" or "other") ||
            item.Version != null && (!Version.TryParse(item.Version, out var v) || v.ToString() != item.Version))
            throw new InvalidDataException("Invalid crash metadata");
        var p = item.Recording;
        if (p != null)
        {
            Check.Id(p.Project);
            if (p.Schema != 1 || p.Hz <= 0 || p.Navigation is not ("bfs" or "astar") ||
                !Digest(p.Hash) || !Digest(p.Contract) || p.Tick < 0 || item.Seed == null || item.Version == null)
                throw new InvalidDataException("Invalid crash recording");
            if (p.Inputs != null)
            {
                if (p.Inputs.Length > CrashEvents || p.Tick > CrashTicks)
                    throw new InvalidDataException("Crash recording exceeds replay limits");
                long last = 0;
                foreach (var e in p.Inputs)
                {
                    if (e == null || e.Issued < last || e.Issued > p.Tick || e.At < e.Issued || e.At > CrashTicks)
                        throw new InvalidDataException("Invalid recorded command time");
                    last = e.Issued;
                    ValidateEvent(e);
                }
            }
        }
        if (item.Attempt is { } attempt)
        {
            if (item.Phase != "command" || p?.Inputs == null || attempt.At != p.Tick || attempt.Issued != p.Tick)
                throw new InvalidDataException("Unexpected failed command");
            ValidateEvent(attempt);
        }
        return item;

        static void ValidateEvent(Event e)
        {
            Check.Id(e.Action);
            if (e.Via.HasValue)
            {
                var canonical = e.ToInput().Data!.Value;
                if (canonical.GetRawText() != e.Via.Value.GetRawText())
                    throw new InvalidDataException("Expected a canonical grid route");
            }
        }
    }

    // Review and export work without opening a project or evaluating game code.
    internal static object CrashCommand(Args args)
    {
        string action = args[2];
        if (action == "review") args.Expect(4, "inputs");
        else if (action == "export") args.Expect(4, "inputs", "confirm", "output");
        else if (action == "replay") args.Expect(4, "project");
        else throw new ArgumentException("Expected crash review, export or replay");
        var item = ReadCrash(args[3]);
        if (action == "replay") return ReplayFailure(args, item);

        int? inputCount = item.Recording?.Inputs?.Length;
        if (args.Has("inputs") && inputCount == null)
            throw new InvalidDataException("No input journal was captured");
        if (!args.Has("inputs") && item.Recording is { } packet)
            item = item with { Recording = packet with { Inputs = null }, Attempt = null };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(item, CrashFormat);
        string fingerprint = Wire.Digest(bytes);
        if (action == "review")
            return new { preview = item, fingerprint, inputCount, bytes = bytes.Length, saved = false, sent = false };
        if (args.Get("confirm") != fingerprint)
            throw new InvalidOperationException("Review this selection and confirm its current fingerprint");
        string path = Path.GetFullPath(args.Get("output") ?? throw new ArgumentException("Missing --output"));
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a new JSON output file");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            file.Write(bytes);
        return new { file = path, fingerprint, bytes = bytes.Length, saved = true, sent = false };
    }

    static object ReplayFailure(Args args, Crash item)
    {
        if (item.Phase is not ("command" or "step"))
            throw new InvalidDataException("Only a simulation step or command can be replayed");
        if (item.Recording is not { Inputs: { } log } p || (item.Phase == "command" && item.Attempt == null))
            throw new InvalidDataException("Missing input journal or failed command");
        using var project = new Project(args.Get("project") ?? Project.Default);
        if (p.Project != project.Id || p.Hz != project.Hz || item.Seed != project.Seed ||
            p.Navigation != project.Design.Navigation)
            throw new InvalidDataException("Expected matching game, seed, clock and navigation");

        using var session = new Session(project.Create, project.Contract, "crash", p.Hz, project.Seed);
        void ValidateAction(Event e)
        {
            if (!session.Game.Actions.Any(a => a.Id == e.Action && a.TakesPath == e.Via.HasValue &&
                    (a.TakesCell || e.X == 0 && e.Z == 0)))
                throw new InvalidDataException("Invalid crash action");
        }
        foreach (var e in log)
        {
            while (session.Game.Tick < e.Issued) session.Advance(1);
            ValidateAction(e);
            session.Submit(e.ToInput(), at: e.At);
        }
        while (session.Game.Tick < p.Tick) session.Advance(1);
        if (session.Game.Hash() != p.Hash)
            throw new InvalidDataException("World before the failed operation does not match");
        if (item.Attempt != null) ValidateAction(item.Attempt);
        var command = item.Attempt?.ToInput();
        Fault? observed = null;
        string? localMethod = null;
        try
        {
            if (command == null) session.Advance(1);
            else session.Submit(command);
        }
        catch (Exception ex) { observed = DescribeFault(ex, out localMethod); }
        var after = session.Game.Hash();
        if (observed != null && (session.Game.Tick != p.Tick || after != p.Hash))
            throw new InvalidDataException("The failing operation did not restore the expected state");
        return new { status = observed == null ? "completed" :
                observed.Site == item.Fault.Site ? "same-failure" : "different-failure",
            sameBuild = p.Contract == project.Contract, p.Tick, before = p.Hash, item.Phase,
            attemptedTick = item.Phase == "step" ? p.Tick + 1 : p.Tick, localMethod,
            after, afterTick = session.Game.Tick, expected = item.Fault, observed, sent = false };
    }
#endif
}
