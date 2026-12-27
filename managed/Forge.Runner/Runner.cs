using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Forge;

// Same projects, timeline, simulation, MCP and GPU paths as Studio. Only play loads SDL.
internal static class Runner
{
    static readonly string[] Commands = ["doctor","create","validate","design","actions","command","simulate",
        "snapshot","fork","switch","branches","replay","compare","inspect","context","support","capture","reconstruct",
        "profile","benchmark","mcp","scenario","release","publish","update","telemetry","trailer","play","build"];

    static int Main(string[] argv)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = Console.InputEncoding = new UTF8Encoding(false);
        try
        {
            var a = new Args(argv);
            if (a.Op=="mcp" && !a.Has("live")) return McpSession(a);
            Console.WriteLine(Wire.Text(Execute(a)));
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine(Wire.Text(new {ok=false,error=e.Message,type=e.GetType().Name}));
            if (Environment.GetEnvironmentVariable("FORGE_TRACE")=="1") Console.Error.WriteLine(e);
            return 1;
        }
    }

    static object Execute(Args a)
    {
        if (a.Op=="help") return new {engine="Forge.Runner", commands=Commands, reconstruct=Reconstruct.Usage, distribution=Delivery.Help, crashes=Diagnostics.CrashHelp, telemetry=TelemetryCommands.Help,
            build="build linux --release --project PATH (Linux x64 with local ForgePlay)",
            play="play --project PATH [--session NAME] [--branch NAME] [--width 1920 --height 1080] [--locale ru|en] [--sound on|off] [--slow-frames N] [--method off|taa|dlaa|dlss|xess|fsr --preset NAME --module PATH --app-id GUID --slot-wait-us N --vsync on|off --frame-generation on|off --streamline-module PATH --generated-frames N --graphics-menu on|off --graphics-profile DIR --dlss-module PATH --xess-module PATH --fsr-module PATH --background-dlss on|off --render-ahead auto|adaptive|0 --motion-samples N --gpu-budget-ms N --ray-shadows off|hard|soft --reflections on|off --ray-ao on|off --ray-gi on|off --ray-reconstruction on|off] [--reflex off|on|boost --reflex-module PATH --reflex-limit FPS] (SDL2 + SDL2_ttf)",
            trailer="trailer check|preview|render PLAN [--expect DIGEST] [--captions vtt] [--sound effects|off]",
            usage="scenario NAME --project PATH [--session NAME]", rendering="--shading forward|deferred --view color|normals|depth|ao|light --layers all"};
        if (!Commands.Contains(a.Op) || a.Has("live") || a.Has("ui"))
            throw new ArgumentException("Unsupported Runner command or option. Use help to list commands.");
        if (a.Op=="support" && a[1]=="crash") return Diagnostics.CrashCommand(a);
        if (a.Op == "telemetry") return TelemetryCommands.Execute(a);
        if (Delivery.Handles(a.Op)) return Delivery.Execute(a);
        if (a.Op=="doctor") return new {engine="0.4.0",platform=RuntimeInformation.RuntimeIdentifier,
            kernel=Kernel.Abi, native=new[]{"core","modules","renderer"}.Select(Project.Native).ToArray()};
        if (a.Op=="create")
        {
            string sample=a.Get("sample") ?? (a.Has("2d")?"orbit":"depot");
            if ((a.Has("2d") && sample!="orbit") || (a.Has("3d") && sample=="orbit"))
                throw new ArgumentException("Sample and dimension do not match");
            return Project.Scaffold(a[1],sample);
        }
        if (a.Op == "trailer")
        {
            string root = Path.GetFullPath(a.Get("project") ?? Project.Default);
            return Trailer.Run(root, SessionRoot(root, a), a);
        }
        if (a.InspectFrame)
            return Frames.Inspect(SessionRoot(Path.GetFullPath(a.Get("project") ?? Project.Default), a), a);
        if (a.Op=="build")
        {
            a.Expect(2, "project", "release");
            if (a[1] != "linux" || !a.Has("release") || !OperatingSystem.IsLinux())
                throw new ArgumentException("Expected build linux --release on Linux x64");
            using var game = Open(a);
            ProjectGraph.Validate(game.Root);
            return game.PackageLinux();
        }
        if (a.Op=="play") WindowPlayer.Validate(a);
        using var project = Open(a);
        if (a.Op=="reconstruct") return WithSession(project,a,(s,_)=>Reconstruct.Run(a,s.Game,project.Design));
        if (a.Op=="play") return WithSession(project,a,(s,host)=>WindowPlayer.Run(project,s,host,a));
        if (a.Op=="support" && a[1]=="verify") return Diagnostics.Verify(project,a[2]);
        if (a.Op=="support" && a[1]=="batch") return Diagnostics.Batch(project,Console.OpenStandardInput());
        if (a.Op=="validate") return ProjectGraph.Validate(project.Root);
        return WithSession(project,a,(session,host) => a.Op=="scenario"
            ? Scenario(project, session, host, a)
            : host.Execute(a));
    }

    static Project Open(Args args)
    {
        var p=new Project(args.Get("project")??Project.Default,Preferences.From(args));
        p.Design.Validate(p.Create());
        return p;
    }

    static int McpSession(Args args)
    {
        using var project=Open(args);
        return WithSession(project,args,(s,host) =>
        {
            if (args.Get("branch") is string start) s.Switch(start);
            host.PinCatalog();
            return new Mcp(s.Game.Actions).Run(parts=>host.Execute(new Args(parts)));
        });
    }

    // OS-specific binaries are part of the recording contract. Keep Studio saves separate.
    static string SessionRoot(string project, Args a) =>
        Path.Combine(project, ".forge", "runner", RuntimeInformation.RuntimeIdentifier, Check.Id(a.Get("session") ?? "main"));

    static T WithSession<T>(Project p, Args a, Func<Session,Host,T> body)
    {
        var root=SessionRoot(p.Root,a);
        var name=Path.GetFileName(root);
        Directory.CreateDirectory(root);
        using var writer=new FileStream(Path.Combine(root,"writer.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        string file=Path.Combine(root,"session.json");
        using var session=new Session(p.Create,p.Contract,name,p.Hz,p.Seed,file);
        return body(session,new Host(p,session,root,file));
    }

    sealed record Scheduled(long At, Input Input);
    sealed record Plan(long Ticks, Scheduled[] Commands);

    static object Scenario(Project project, Session session, Host host, Args a)
    {
        if (a.Has("branch") || !session.Dirty)
            throw new InvalidOperationException("Scenario requires an unused --session without --branch");
        string name=Check.Id(a[1]);
        var file=Path.Combine(project.Root,"scenarios",name+".json");
        var plan=JsonSerializer.Deserialize<Plan>(File.ReadAllBytes(file),Wire.Json)
            ?? throw new InvalidDataException("Missing scenario");
        if (plan.Ticks is <1 or >10_000_000 || plan.Commands is not {Length: <=4096})
            throw new InvalidDataException("Invalid scenario limits");
        int index=0;
        foreach (var command in plan.Commands)
        {
            var input=command?.Input;
            if (command==null || input==null || command.At<session.Game.Tick || command.At>=plan.Ticks ||
                !session.Game.Actions.Any(x=>x.Id==input.Action && (x.TakesCell || (input.X==0 && input.Z==0))))
                throw new InvalidDataException($"Invalid scenario command {index}");
            session.Advance(command.At-session.Game.Tick);
            session.Submit(input,"scenario-"+index++);
        }
        session.Advance(plan.Ticks-session.Game.Tick);
        var hash=session.Game.Hash();
        if (session.Rejection!=null || session.Read("A",cold:true).Hash()!=hash)
            throw new InvalidDataException("Scenario replay diverged or rejected a command");
        host.Save();
        return new {project=project.Id,scenario=name, tick=session.Game.Tick, hash, score=session.Game.Score,
            commands=index, replay=true, world=session.Game.Inspect(0)};
    }
}
