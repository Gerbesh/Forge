#if !PLAYER
using System.Text.Json;

namespace Forge;

internal static partial class Diagnostics
{
    // A cross-build comparison is opt-in. The original replay format still requires
    // exact native, SDK and game binaries. This format never chooses code to load.
    sealed record Regression(int Schema, Packet Recording, int Seed, long? DemoToFullAt, string[]? Worlds);
    const int MaxCaseTick=4096, MaxCaseEvents=256, MaxCaseBytes=1024*1024;
    static readonly JsonSerializerOptions CaseFormat=new(Strict) { RespectRequiredConstructorParameters=true };

    static bool Digest(string? value) => value is {Length:64} && value.All(char.IsAsciiHexDigit);

    static void CheckCase(Project project, Regression item)
    {
        if(item is not {Schema:1,Recording:{Schema:1} p} || p.Project!=project.Id || p.Hz!=project.Hz ||
            item.Seed!=project.Seed || p.Navigation!=project.Design.Navigation)
            throw new InvalidDataException("Expected matching project, seed, clock and navigation");
        if(!Digest(p.Contract) || !Digest(p.Hash) || p.Tick is <0 or >MaxCaseTick ||
            item.DemoToFullAt<0 || item.DemoToFullAt>p.Tick)
            throw new InvalidDataException("Invalid case metadata or tick outside 0..4096");
        if(p.Inputs is null)
        {
            if(item.Worlds!=null) throw new InvalidDataException("Input journal is absent");
            return;
        }
        if(p.Inputs.Length>MaxCaseEvents) throw new InvalidDataException("Case exceeds 256 actions");
        var game=project.Create();
        game.Start(project.Seed);
        long prev=0;
        foreach(var cmd in p.Inputs)
        {
            if(cmd==null || cmd.Issued<prev || cmd.Issued>p.Tick || cmd.At<cmd.Issued || cmd.At>MaxCaseTick ||
               !game.Actions.Any(a=>a.Id==cmd.Action && a.TakesPath==cmd.Via.HasValue &&
                   (a.TakesCell || cmd.X==0 && cmd.Z==0)))
                throw new InvalidDataException("Invalid case action or scheduled tick");
            Check.Id(cmd.Action);
            if(cmd.Via.HasValue) cmd.ToInput();
            prev=cmd.Issued;
        }
    }

    static string[] Trace(Project project, Packet packet)
    {
        var events=packet.Inputs!;
        using var session=new Session(project.Create,project.Contract,"regression",project.Hz,project.Seed);
        var hashes=new string[packet.Tick+1];
        int i=0;
        for(int tick=0;tick<=packet.Tick;tick++)
        {
            if(tick>0) session.Advance(1);
            while(i<events.Length && events[i].Issued==tick)
            {
                var e=events[i++];
                session.Submit(e.ToInput(),"event-"+i,at:e.At);
            }
            hashes[tick]=session.Game.Hash();
            if(!Digest(hashes[tick])) throw new InvalidDataException("Expected a hexadecimal SHA-256 world hash");
        }
        return hashes;
    }

    static object Review(Project project, string state, Packet packet, Args args)
    {
        var item=new Regression(1,packet,project.Seed,args.Number("edition-step"),null);
        CheckCase(project,item);
        if(packet.Inputs!=null)
        {
            var trace=Trace(project,packet);
            if(trace[^1]!=packet.Hash)
                throw new InvalidDataException("This input journal does not reconstruct the selected world");
            item=item with {Worlds=trace};
        }
        var bytes=JsonSerializer.SerializeToUtf8Bytes(item,CaseFormat);
        if(bytes.Length>MaxCaseBytes) throw new InvalidDataException("Case exceeds 1 MiB");
        string fingerprint=Wire.Digest(bytes);
        if(args[1]=="review") return new {preview=item,fingerprint,bytes=bytes.Length,saved=false,sent=false};
        if(args.Get("confirm")!=fingerprint)
            throw new InvalidOperationException("Run support review with the same selection and confirm its current fingerprint");
        string path=Path.Combine(state,"reports",Guid.NewGuid().ToString("N")+".case.json");
        Wire.Atomic(path,bytes);
        return new {file=path,fingerprint,bytes=bytes.Length,saved=true,sent=false};
    }

    internal static object Verify(Project project,string file)
    {
        using var stream=File.OpenRead(file);
        if(stream.Length>MaxCaseBytes) throw new InvalidDataException("Case exceeds 1 MiB");
        var item=JsonSerializer.Deserialize<Regression>(stream,CaseFormat) ?? throw new InvalidDataException("Empty case");
        CheckCase(project,item);
        var recording=item.Recording;
        if(recording.Inputs==null) throw new InvalidDataException("Missing input journal. Review with --inputs to enable reproduction.");
        if(item.Worlds is not { } expected || expected.Length!=recording.Tick+1 || !expected.All(Digest) || expected[^1]!=recording.Hash)
            throw new InvalidDataException("Incomplete or inconsistent world trace");
        var actual=Trace(project,recording);
        int[] differences=Enumerable.Range(0,actual.Length).Where(i=>expected[i]!=actual[i]).ToArray();
        object? firstDifference=null;
        if(differences.Length>0)
        {
            int tick=differences[0];
            firstDifference=new {tick,expected=expected[tick],actual=actual[tick],
                actions=recording.Inputs.Where(e=>e.At==tick || e.Issued==tick).Select(e=>e.Action).ToArray()};
        }
        return new {matches=differences.Length==0,sameBuild=recording.Contract==project.Contract,
            steps=actual.Length,differentTicks=differences.Length,firstDifference,item.DemoToFullAt,sent=false};
    }
}
#endif
