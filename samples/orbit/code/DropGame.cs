using Forge;
using System.Text.Json;
namespace Orbit;

// All positions are generated on the CPU. A saved flight carries its trajectory,
// so the replay from a snapshot needs no live simulation object or GPU.
public sealed partial class DropGame : IGame
{
    sealed record Config(int Abi,string Solver,string Language);
    sealed record Flight(long Start,int Tube,BallFrame[] Frames,int Lane,int Points)
    {
        public long End=>Start+Frames.Length-1;
    }
    sealed record State(int Schema,long Tick,Flight[] Flights);
    static readonly string[] Names=["left","center","right"];
    static readonly float[] Tubes=[-4.3f,0,4.3f];
    static readonly int[] RapierTargets=[2,1,4],SimpleTargets=[1,3,1];
    // The frictionless solver lands in other slots. Each bonus must be reachable.
    int[] Gold=>config.Solver=="simple"?SimpleTargets:RapierTargets;
    static readonly Pin[] Pins=Enumerable.Range(0,4).SelectMany(row=>
        (row%2==0?new float[]{-5.2f,-2.6f,0,2.6f,5.2f}:new float[]{-3.9f,-1.3f,1.3f,3.9f})
        .Select(x=>new Pin(x,2-row*1.43f,row%2==0?.25f:.30f))).ToArray();
    Config config=null!;
    GameContent data=null!;
    Rules rules=null!;
    IDropSolver solver=null!;
    State state=new(1,0,[]);
    string T(string key)=>data.Text(key);
    Flight? Current=>state.Flights.LastOrDefault();
    int Index=>Current==null?0:(int)Math.Clamp(Tick-Current.Start,0,Current.Frames.Length-1);
    BallFrame Ball=>Current==null?new(0,3.85f,0):Current.Frames[Index];
    int Completed=>state.Flights.Length-(Active?1:0);
    int Target=>Gold[Math.Min(2,Completed)];
    public bool Flat=>true;
    public long Tick=>state.Tick;
    public int Score=>state.Flights.Where(f=>f.End<=Tick).Sum(f=>f.Points);
    public bool Active=>Current!=null && Tick<Current.End;
    public bool Waiting=>!Active&&Completed is 1 or 2;
    int Objective=>rules.Language=="off"?60:80;
    public GameInfo Info=>new(T("title"),41,42,42,new(new(0,.35f,0),new(0,0,20),20),T(Objective==80?"goal":"plainGoal"));
    public IReadOnlyList<ActionSpec> Actions=>[new("left",T("left"),"Z"),new("center",T("center"),"X"),new("right",T("right"),"C")];
    public string Status=>Completed==3?T(Score>=Objective?"won":"done"):T("shots")+" "+(Completed+1)+" / 3  ·  "+T(Active?"flying":"ready");
    public string Hint=>T(Completed==3?"tip.done":rules.Language=="off"?"tip.first":Active?"tip.flying":Completed>0?"tip.next":"tip.first");
    public Input? PickAction(uint id)=>id is >=60 and <=62&&CanApply(Names[id-60])?new(Names[id-60]):null;
    public string Label(uint id)=>id switch{41=>T("actor"),42=>T("cargo"),43=>T("peg"),>=50 and <=54=>T("bank")+" "+(id-49),_=>T("machine")};
    public Cell? PickCell(uint id)=>null;
    public Input? Place(Cell c)=>null;
    public void Configure(GameContent content)
    {
        data=content;
        config=data.Resource("mods/rules.json",path=>JsonSerializer.Deserialize<Config>(File.ReadAllBytes(path),Wire.Json)
            ?? throw new InvalidDataException("No orbit rules"));
        solver=Physics2D.Create(config.Solver);
        rules=data.Resource("mods",dir=>{
            string[] candidates=config.Language switch{"lua"=>["bonus.lua"],"wasm"=>["bonus.wasm","bonus.wat"],"off"=>[],
                _=>throw new InvalidDataException("Unknown language")};
            string? path=candidates.Select(f=>Path.Combine(dir,f)).FirstOrDefault(File.Exists);
            return new Rules(path==null?"off":config.Language,path==null?[]:File.ReadAllBytes(path),config.Abi);
        });
    }
    public void Start(int seed)=>state=new(1,0,[]);
    public bool CanApply(string id)=>!Active&&Completed<3&&Names.Contains(id);
    public void Step(long tick)
    {
        if(tick<Tick)throw new ArgumentOutOfRangeException(nameof(tick));
        state=state with{Tick=tick};
    }
    static int Lane(float x)=>Math.Clamp((int)((x+6.5f)/2.6f),0,4);
    int Award(int turn,int lane,uint hits)=>rules.Evaluate(Gold[turn]==lane?20:10,(int)hits,turn+1);
    public void Apply(Input input)
    {
        if(!CanApply(input.Action))throw new InvalidOperationException(T("busy"));
        int tube=Array.IndexOf(Names,input.Action);
        var frames=solver.Trace(new(Tubes[tube],3.85f,tube==2?-1.5f:.84f,-1,6.45f,-3.92f,.21f,9.81f),Pins);
        int lane=Lane(frames[^1].X);
        int award=Award(Completed,lane,frames[^1].Hits);
        state=state with{Flights=[..state.Flights,new(Tick,tube,frames,lane,award)]};
    }
    public byte[] Save()=>JsonSerializer.SerializeToUtf8Bytes(state);
    public string Hash()=>Wire.Digest(Save());
    public void Restore(byte[] snapshot)
    {
        var next=JsonSerializer.Deserialize<State>(snapshot)??throw new InvalidDataException("Missing Orbit state");
        if(next.Schema!=1||next.Tick<0||next.Flights is not {Length:<=3})throw new InvalidDataException("Invalid Orbit snapshot");
        long last=0;
        int turn=0;
        foreach(var f in next.Flights)
        {
            if(f.Start<last||f.Start>next.Tick||f.Tube is <0 or >2||f.Frames is not {Length:>=2 and <=400}
                || f.Frames.Any(p=>!float.IsFinite(p.X+p.Y)||Math.Abs(p.X)>6.5f||p.Hits>100000)
                || f.Frames[^1].Y> -3.92f||Lane(f.Frames[^1].X)!=f.Lane||f.Points!=Award(turn++,f.Lane,f.Frames[^1].Hits))
                throw new InvalidDataException("Corrupt Orbit flight");
            last=f.End;
        }
        state=next;
    }
    IEnumerable<object> History()
    {
        yield return new{tick=0,order=0,action="Ready",from=new[]{0,0,0}};
        int turn=0;
        foreach(var f in state.Flights){
            yield return new{tick=f.Start,order=++turn,action="Dispatched",from=new[]{(int)Tubes[f.Tube],0,0}};
            if(f.End<=Tick)yield return new{tick=f.End,order=turn,action="Delivered",from=new[]{(int)f.Frames[^1].X,0,0}};
        }
    }
    public object Inspect(uint id)
    {
        if(id is >=60 and <=62)return new{id,kind="tube",action=Names[id-60],source="code/DropGame.cs#Apply"};
        if (id==42||id is >=50 and <=54) {
            int lane=id==42?Target:(int)id-50;
            return new{id,kind="slot",lane,points=lane==Target?20:10,source="code/DropGame.cs#Award"};
        }
        if(id==43)return new{id,kind="pins",pins=Pins,source="code/Cabinet.cs#Triangles"};
        return new{id,kind=id==0?"world":"probe",tick=Tick,state=Active?"Flying":Completed==3?"Done":"Ready",
            score=Score,objective=Objective,won=Completed==3&&Score>=Objective,completed=Completed,hits=Ball.Hits,target=42,goalLane=Target,
            solver=config.Solver=="rapier"?"Rapier 2D":"Impulse 2D",mod=rules.Language,
            position=new[]{Ball.X,Ball.Y,0},history=History(),source="code/DropGame.cs#Apply",
            route=Current?.Frames.Take(Index+1).Reverse().Skip(1).Select(a=>new[]{a.X,a.Y,0}).ToArray()??[],
            awards=state.Flights.Take(Completed).Select(f=>new{f.Lane,f.Points,f.End})};
    }
}
