using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
namespace Forge;

internal sealed class Args
{
    readonly Dictionary<string, string> flags = new();
    readonly List<string> args = new();
    public string this[int n] => args.Count > n ? args[n] : throw new ArgumentException("Missing argument " + n);
    public string Op => args.Count == 0 ? "help" : args[0];
    public bool InspectFrame => Op == "inspect" && this[1] is "pixel" or "region";
    public Args(params string[] input)
    {
        for (int i = 0; i < input.Length; i++)
        {
            string key = input[i];
            if (!key.StartsWith("--", StringComparison.Ordinal)) { args.Add(key); continue; }
            if (key is "--2d" or "--3d" or "--dev" or "--release" or "--live" or "--ui" or "--render" or "--inspect" or "--record" or "--help" or "--inputs" or "--undo" or "--route" or "--compare" or "--pose") flags.Add(key, "1");
            else if (++i < input.Length && !input[i].StartsWith("--")) flags.Add(key, input[i]);
            else throw new ArgumentException("Expected value for " + key);
        }
    }
    public string? Get(string s) => flags.GetValueOrDefault("--" + s);
    public void Expect(int words, params string[] options)
    {
        if (args.Count != words || flags.Keys.Any(key => !options.Contains(key[2..])))
            throw new ArgumentException($"Unexpected arguments for {Op}. Allowed options: --{string.Join(", --", options)}");
    }
    public bool Has(string s) => flags.ContainsKey("--" + s);
    public bool Layers => Get("layers") switch
    {
        null => false, "all" => true, _ => throw new ArgumentException("Expected --layers all")
    };
    public int Int(string s, int fallback) => Get(s) is string v ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;
    public int SlowFrameLimit()
    {
        int keep = Int("slow-frames", 0);
        if (Has("slow-frames") && keep is < 1 or > 256)
            throw new ArgumentOutOfRangeException("slow-frames", "Expected 1..256 frames");
        return keep;
    }
    public long? Number(string s) => Get(s) is string v ? long.Parse(v, CultureInfo.InvariantCulture) : null;
}
#if WINDOWS
internal static class Program
{
    internal static readonly string[] Commands = ["doctor", Reconstruct.Usage, "create NAME [--2d|--3d] [--sample depot|cleanup|orbit|line]", "validate", "run", "actions", "inspect world", "inspect entity ID", "command ACTION [--x X --z Z | --via JSON] [--expected REV] [--id KEY] [--at TICK]", "simulate --ticks N | --days N", "capture [--ui]", "inspect pixel X Y --frame ID", "inspect region X Y WIDTH HEIGHT --frame ID [--limit N]", "snapshot NAME", "fork NAME [--point POINT | --tick N]", "switch NAME", "branches", "replay", "context ID [--code N]", "profile --duration N [--slow-frames N]", "benchmark --render --frames N [--slow-frames N]", "mcp", "build windows --release [--graphics-menu on --streamline-module DLL --dlss-module DLL --vulkan-dlss-module DLL --app-id GUID --fsr-module DLL --xess-module DLL --vulkan-xess-module DLL --reflex-module DLL --dxc-dir PATH --motion-samples N] | --dev"];
    [STAThread]
    static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
#if PLAYER
        string phase = "startup";
#endif
        try
        {
#if PLAYER
            // No CLI, IPC or arbitrary project loading in the standalone executable.
            var metrics = Diagnostics.ConfigurePlayer(ref args);
            using var p=new Project(Project.Home);
            if (args is ["--check-transfer", var profileId, var sourceContract])
            {
                InstalledProfile.CheckTransfer(p, profileId, sourceContract);
                return 0;
            }
            using var gate = InstalledProfile.Open(out var save);
            using var s=new Session(p.Create,p.Contract,"play",p.Hz,p.Seed,save);
            var collector = metrics?.Start(p);
            phase = "player";
            try
            {
                if (args is ["--smoke"] or ["--smoke", "--headless"])
                {
                    if (args.Length == 1)
                    {
                        var v = new View { Design = p.Design };
                        long start = collector?.Timing == true ? Stopwatch.GetTimestamp() : 0;
                        v.Render(s.Game, 1920, 1080);
                        if (collector?.Timing == true) collector.Render(Stopwatch.GetElapsedTime(start));
                        if (v.Triangles == 0) return 1;
                    }
                    Diagnostics.StepPlayer(p, s, collector);
                    metrics?.Save(collector!);
                    return 0;
                }
                ApplicationConfiguration.Initialize();
                using var player = new Player(s, null, p, metrics: collector);
                if (WindowsGraphics.Open(p,save) is { } graphics) player.EnableGraphics(graphics);
                Application.Run(player);
                if (save != null) s.Save(save);
                metrics?.Save(collector!);
                return 0;
            }
            catch (Exception ex) { Diagnostics.CaptureFailure(ex, phase, p, s); throw; }
#else
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.InputEncoding = new UTF8Encoding(false);
            var cfg = new Args(args);
            if (cfg.Op == "help") return Print(new { engine = "Forge", commands = Commands.Concat(Delivery.Help).Concat(Diagnostics.CrashHelp).Concat(TelemetryCommands.Help).Concat(["ui-check", "ui-preview [--data FILE --state ID --focus ACTION --output FILE]", "video [--ui] [--from N --to N]", "trailer check PLAN", "trailer preview PLAN", "trailer render PLAN [--expect DIGEST] [--captions burn|vtt] [--sound effects|off]", "support preview | save | replay FILE [--inputs]", "support review | export --confirm DIGEST [--inputs] [--edition-step N] | verify FILE", "design", "reload --live [--undo]", "compare A B", "capture --ui [--route] [--compare]"]), options = new[] { "--project PATH", "--session NAME", "--locale ru|en", "--light day|dusk|night", "--view color|normals|depth|ao|light", "--layers all", "--bloom on|off", "--shading forward|deferred", "--navigation bfs|astar" } });
            if (cfg.Op == "support" && cfg[1] == "crash") return Print(Diagnostics.CrashCommand(cfg));
            if (cfg.Op == "telemetry") return Print(TelemetryCommands.Execute(cfg));
            if (Delivery.Handles(cfg.Op)) return Print(Delivery.Execute(cfg));
            if (cfg.Op == "doctor") return Print(new
            {
                engine = "0.4.0",
                kernel = Kernel.Abi,
                managed = Environment.Version.ToString(),
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                sdk = Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Any(d => File.Exists(Path.Combine(d, "dotnet.exe"))),
                renderer = File.Exists(Path.Combine(Project.Home, "forge_renderer.dll")),
                platform = "windows-x64"
            });
            if (cfg.Op == "create")
            {
                string sample=cfg.Get("sample") ?? (cfg.Has("2d")?"orbit":"depot");
                if ((cfg.Has("2d") && sample!="orbit") || (cfg.Has("3d") && sample=="orbit"))
                    throw new ArgumentException("Sample and dimension do not match");
                return Print(Project.Scaffold(cfg[1],sample));
            }
            string name = Check.Id(cfg.Get("session") ?? "main");
            string root = Path.GetFullPath(cfg.Get("project") ?? Project.Default);
            if (cfg.Op=="ui-preview") return Print(OrderPanel.Preview(root,cfg));
            if (cfg.Op == "trailer") return Print(Trailer.Run(root, Path.Combine(root, ".forge", "sessions", name), cfg));
            if (cfg.Has("live")) return Bridge.Client(root, name, args, cfg.Op == "mcp");
            string state = Path.Combine(root, ".forge", "sessions", name);
            if (cfg.InspectFrame) return Print(Frames.Inspect(state, cfg));
            var p = new Project(root, Preferences.From(cfg));
            if (cfg.Op=="support" && cfg[1]=="verify") return Print(Diagnostics.Verify(p,cfg[2]));
            if (cfg.Op == "validate")
            {
                var report = ProjectGraph.Validate(root);
                p.Design.Validate(p.Create());
                return Print(report);
            }
            if (cfg.Op == "ui-check") { p.Design.Validate(p.Create()); return Print(new { ok = true, locales = new[] { "ru", "en" }, screen = "order", design = p.Design.Report }); }
            if (cfg.Op == "build")
            {
                if (cfg[1] != "windows") throw new NotSupportedException("Only windows-x64 available");
                if (Directory.Exists(Path.Combine(root, "entities"))) ProjectGraph.Validate(root);
                p.Design.Validate(p.Create());
                return Print(p.Package(cfg.Has("dev"),WindowsGraphics.Select(p,cfg)));
            }
            Directory.CreateDirectory(state);
            using var writer = new FileStream(Path.Combine(state, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            string file = Path.Combine(state, "session.json");
            using var s = new Session(p.Create, p.Contract, name, p.Hz, p.Seed, file);
            var host = new Host(p, s, state, file);
            if (cfg.Get("branch") is string start && cfg.Op is "run" or "mcp") s.Switch(start);
            if (cfg.Op == "mcp")
            {
                host.PinCatalog();
                return new Mcp(s.Game.Actions).Run(a => host.Execute(new Args(a)));
            }
            if (cfg.Op == "reconstruct") return Print(Reconstruct.Run(cfg,s.Game,p.Design));
            if (cfg.Op == "run")
            {
                ApplicationConfiguration.Initialize();
                host.PrepareInteractive();
                using var player = new Player(s, host, p, cfg.Has("compare"), cfg.Has("route"),cfg.Has("pose"));
                Application.Run(player); host.Save(); return 0;
            }
            return Print(host.Execute(cfg));
#endif
        }
        catch (Exception e)
        {
#if !PLAYER
            Console.WriteLine(Wire.Text(new { ok = false, error = e.Message, type = e.GetType().Name }));
            if (Environment.GetEnvironmentVariable("FORGE_TRACE") == "1") Console.Error.WriteLine(e);
#else
            Diagnostics.CaptureFailure(e, phase);
#endif
            return 1;
        }
    }
    internal static int Print(object obj) { Console.WriteLine(Wire.Text(obj)); return 0; }
}

#endif
internal sealed partial class Host(Project p, Session s, string state, string file)
{
    internal Project Project => p;
    internal string Root { get; } = p.Root;
    internal void Save() => s.Save(file);
    internal string State => state;
#if !PLAY_ONLY
    public object Execute(Args a)
    {
        // Frame queries are immutable reads, including through an already open MCP session.
        if (a.InspectFrame) return Frames.Inspect(state, a);
        string start = s.Branch;
        bool temporary = a.Get("branch") is string requested && requested != start;
        try
        {
            if (temporary) s.Switch(a.Get("branch")!);
            var r = Invoke(a);
            return r;
        }
        finally
        {
            if (temporary && a.Op is not ("fork" or "switch")) s.Switch(start);
            Save();
        }
    }
    object Invoke(Args a)
    {
        int w = a.Int("width", 1920), h = a.Int("height", 1080);
        switch (a.Op)
        {
            case "inspect":
                return a[1] switch
                {
                    "world" => s.Report(),
                    "entity" => s.Game.Inspect(uint.Parse(a[2])),
                    _ => throw new ArgumentException("Expected world, entity, pixel or region")
                };
#if !PLAYER
#if WINDOWS
            case "video": return Player.Video(s, this, a);
#endif
            case "support": return Diagnostics.Handle(p, s, state, a);
#endif
            case "actions": return s.Game.Actions;
            case "design": return new { contract = p.Contract, design = p.Design.Report, branch = s.Branch, tick = s.Game.Tick, hash = s.Game.Hash() };
            case "compare": return Compare(a[1], a[2]);
            case "command":
                var spec = s.Game.Actions.FirstOrDefault(c => c.Id == a[1]) ?? throw new ArgumentException("Unknown game action");
                if (a.Has("x") != spec.TakesCell || a.Has("z") != spec.TakesCell)
                    throw new ArgumentException(spec.TakesCell ? "Action needs --x and --z" : "Action takes no coordinates");
                if (a.Has("via") != spec.TakesPath)
                    throw new ArgumentException(spec.TakesPath ? "Expected --via [[x,z],...]" : "Action takes no path");
                var input = a.Get("via") is { } via
                    ? GridRoute.Create(spec.Id, GridRoute.Read(JsonSerializer.Deserialize<JsonElement>(via)))
                    : new Input(spec.Id, a.Int("x", 0), a.Int("z", 0));
                var receipt = s.Submit(input, a.Get("id"), a.Number("expected"), a.Number("at"));
                return new { receipt, result = s.Report() };
            case "simulate":
                long n = a.Number("ticks") ?? checked((a.Number("days") ?? 0) * 86400 * s.Hz);
                if (n < 0 || (!a.Has("ticks") && !a.Has("days")) || a.Has("ticks") && a.Has("days")) throw new ArgumentException("Specify --ticks N or --days N");
                s.Advance(n); return s.Report();
            case "snapshot": return s.Snapshot(a[1]);
            case "fork":
                if (a.Has("tick") && a.Has("point")) throw new ArgumentException("Pick one fork location");
                s.Fork(a[1], a.Number("tick"), a.Get("point")); return s.Report();
            case "switch": s.Switch(a[1]); return s.Report();
            case "branches": return s.List();
            case "replay":
                var game = s.Read(s.Branch, a.Number("tick"), a.Get("point"), cold: true);
                return new { branch = s.Branch, tick = game.Tick, hash = game.Hash(), matchesHead = game.Tick == s.Game.Tick && game.Hash() == s.Game.Hash(), world = game.Inspect(0) };
            case "capture":
                if (a.Get("camera") is not (null or "overview")) throw new ArgumentException("Unknown camera");
#if WINDOWS
                if (a.Has("ui")) return Player.Preview(s, this, w, h, a);
#else
                if (a.Has("ui")) throw new NotSupportedException("UI captures require Forge Studio on Windows");
#endif
                return Frames.Capture(s, state, w, h, p.Design.ForCapture(a), a.Int("angle", 0) * MathF.PI / 180, Math.Clamp(a.Int("zoom", 100), 30, 400) / 100f, layers: a.Layers);
            case "context" when a.Has("code"): return Source(s.Game,a[1]).Excerpt(a.Int("code",1));
            case "context": return (binding ?? new ProjectGraph.Binding(p.Root))
                .Context(s.Game, s.Branch, a[1], p.Contract, binding != null);
            case "validate": return ProjectGraph.Validate(p.Root);
            case "profile": case "benchmark": return Profile.Run(p, s, a);
            default: throw new ArgumentException("Unknown command " + a.Op);
        }
    }
#endif
}
