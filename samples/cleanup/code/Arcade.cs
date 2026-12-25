using Forge;
using System.Numerics;
using System.Text.Json;

namespace Cleanup;

// The user chooses which spill to remove first. Travel takes 8 ticks per tile
// and scrubbing takes 32 ticks. No movement or timers depend on rendering.
public sealed partial class Arcade : IGame
{
    const int ReadyAt=56, WashTime=32, Speed=8;
    static readonly Cell Dock=new(-4,0), Cafe=new(-1,1), Exit=new(4,0);
    static Cell Spill(string key)=>key=="cafe"?Cafe:Exit;
    static uint SpillId(string key)=>key=="cafe"?33u:34u;
    record SaveData(int Format,int Seed,long Tick,long? Call,long? Decision,string? Priority);
    SaveData state=new(1,0,0,null,null,null);
    record Job(string Key,long Start,Cell[] Path,int Expanded)
    {
        public long Arrive => Start+(Path.Length-1)*Speed;
        public long Finish => Arrive+WashTime;
        public Vector3 Position(long tick)
        {
            long elapsed=Math.Clamp(tick-Start,0,Arrive-Start);
            int i=(int)(elapsed/Speed);
            return Vector3.Lerp(P(Path[i]),P(Path[Math.Min(i+1,Path.Length-1)]),(elapsed%Speed)/(float)Speed);
        }
    }
    static Vector3 P(Cell p)=>new(p.X,0,p.Z);
    GameContent content=null!;
    IGridNavigation solver=GridNavigation.Create("astar");
    Job[] jobs=[];
    Job? Current=>jobs.FirstOrDefault(job=>Tick<job.Finish);
    long SinceCall=>state.Call is long called ? Tick-called : -1;
    public long Tick=>state.Tick;
    public bool Waiting=>SinceCall>=ReadyAt&&state.Decision==null;
    bool Complete=>jobs.Length==2&&Tick>=jobs[1].Finish;
    bool HasBrush=>SinceCall>=ReadyAt;
    bool Washing=>Current is Job job&&Tick>=job.Arrive;
    public bool Active=>SinceCall>=0&&!Waiting&&!Complete;
    string T(string key)=>content.Text(key);
    public GameInfo Info=>new(T("title"),31,32,34,new(new(0,.78f,0),new(6,17,25),19.6f),T("goal"));
    public IReadOnlyList<ActionSpec> Actions=>[new("call",T("call"),"D"),new("exit",T("exit"),"G"),new("cafe",T("cafe"),"C")];
    public string Status=>T(Complete?"done":Waiting?"blocked":SinceCall<0?"idle":!HasBrush?"collect":Washing?"carrying":"next."+Current!.Key);
    public string Hint=>T(Complete?(TrialLost?"tip.late":"tip.delivered"):Waiting?"tip.blocked":SinceCall<0?"tip.idle":"tip.walk");
    public bool CanApply(string id)=>id=="call"?SinceCall<0:Waiting;
    bool TrialLost=>SinceCall>=200 && jobs.All(j=>j.Key!="exit"||j.Finish-state.Call>=200);
    public string Label(uint id)=>T(id switch {31=>"actor",32=>"cargo",33=>"waiting.cafe",34=>"waiting.exit",_=>"scenery"});
    public Cell? PickCell(uint id)=>null;
    public Input? Place(Cell c)=>null;
    public int Score {
        get
        {
            if(SinceCall<0)return 100;
            long WaitingTicks(string key)=>Math.Min(jobs.FirstOrDefault(j=>j.Key==key)?.Finish??Tick,Tick)-state.Call!.Value;
            // A group reaches the exit at ten seconds. A wet exit at that time
            // penalizes the whole group. The café is closer but much quieter.
            return (int)Math.Max(0,100-WaitingTicks("cafe")/40-WaitingTicks("exit")/10-(TrialLost?20:0));
        }
    }
    public void Configure(GameContent data)
    {
        content=data;
        solver=GridNavigation.Create(data.Navigation);
    }
    public void Start(int seed){state=new(1,seed,0,null,null,null);jobs=[];}
    public void Step(long tick)
    {
        if(tick<Tick)throw new ArgumentOutOfRangeException(nameof(tick));
        state=state with {Tick=tick};
    }
    public void Apply(Input input)
    {
        if(input.Action=="call"&&state.Call==null)state=state with {Call=Tick};
        else if(input.Action is "exit" or "cafe" && Waiting)
        {
            jobs=Plan(input.Action,Tick);
            state=state with {Priority=input.Action,Decision=Tick};
        }
        else throw new InvalidOperationException(T("busy"));
    }
    static bool Walkable(int x,int z)=>x is >=-5 and <=5 && z is >=-2 and <=2
        && !(x is 0 or 1 && z is >=-1 and <=1)
        && !(x<=-2 && z>=2);
    private Job[] Plan(string first,long tick)
    {
        int Index(Cell p)=>(p.Z+4)*15+p.X+7;
        Cell Point(int i)=>new(i%15-7,i/15-4);
        Job Leg(Cell from,string goal,long start)
        {
            var route=solver.Search(new(15,9,Index(from),Index(Spill(goal)),i=>Walkable(Point(i).X,Point(i).Z)));
            if(route.Cells==null)throw new InvalidDataException("Spill is unreachable");
            return new(goal,start,[from,..route.Cells.Select(Point)],route.Expanded);
        }
        var a=Leg(Dock,first,tick);
        return [a,Leg(Spill(first),first=="exit"?"cafe":"exit",a.Finish)];
    }
    Vector3 Position
    {
        get
        {
            if(SinceCall<=8)return new(-5,0,-3);
            if(SinceCall<=32)return new(-5,0,-3+(SinceCall-8)/8f);
            if(!HasBrush)return new(-5+Math.Min(1,(SinceCall-32)/8f),0,0);
            if(Current is Job now)return now.Position(Tick);
            return Complete?P(Spill(jobs[1].Key)):P(Dock);
        }
    }
    float Cleaned(string key)=>jobs.FirstOrDefault(j=>j.Key==key) is Job job?
        Math.Clamp((Tick-job.Arrive)/(float)WashTime,0,1):0;
    public byte[] Save()=>JsonSerializer.SerializeToUtf8Bytes(state);
    public string Hash()=>Wire.Digest(JsonSerializer.SerializeToUtf8Bytes(new{state,Score,Position.X,Position.Z,Washing,HasBrush}));
    public void Restore(byte[] snapshot)
    {
        var value=JsonSerializer.Deserialize<SaveData>(snapshot)??throw new InvalidDataException("Empty cleanup snapshot");
        if(value.Format!=1||value.Tick<0||value.Call<0||value.Call>value.Tick||
            (value.Priority==null)!=(value.Decision==null)||
            value.Decision is long t && (value.Priority is not ("exit" or "cafe") || value.Call==null || t-value.Call<ReadyAt || t>value.Tick))
            throw new InvalidDataException("Invalid cleanup snapshot");
        var legs=value.Priority==null?[]:Plan(value.Priority,value.Decision!.Value);
        state=value;jobs=legs;
    }
    IEnumerable<object> History()
    {
        object Event(long tick,string action,Cell cell)=>new{tick,order=1,action,from=new[]{cell.X,0,cell.Z}};
        yield return Event(0,"Ready",new(-5,-3));
        if(state.Call==null)yield break;
        yield return Event(state.Call.Value,"Dispatched",new(-5,-3));
        if(!HasBrush)yield break;
        yield return Event(state.Call.Value+ReadyAt,"Collected",Dock);
        if(state.Decision==null)yield break;
        yield return Event(state.Decision.Value,state.Priority=="cafe"?"FirstCafe":"FirstExit",Dock);
        foreach(var job in jobs)if(Tick>=job.Finish)
            yield return Event(job.Finish,job.Key=="cafe"?"CleanCafe":"CleanExit",Spill(job.Key));
        if(Complete)yield return Event(jobs[1].Finish,"Delivered",Spill(jobs[1].Key));
    }
    public object Inspect(uint id)
    {
        float[] XYZ(Vector3 v)=>[v.X,v.Y,v.Z];
        if(id is 33 or 34)
        {
            string key=id==33?"cafe":"exit";
            return new{id,kind="spill",key,position=XYZ(P(Spill(key))),cleaned=Cleaned(key),source="code/Arcade.cs#Cleaned"};
        }
        if(id==32)return new{id,kind="brush",attached=HasBrush,source="code/Art.cs#Robot"};
        if(id is not (0 or 31))return new{id,kind="arcade"};
        var job=Current;
        return new{id,kind=id==0?"world":"robot",tick=Tick,state=Complete?"Done":Waiting?"Choose":SinceCall<0?"Idle":Washing?"Washing":"Moving",
            hasBrush=HasBrush,priority=state.Priority,satisfaction=Score,rushPenalty=TrialLost?20:0,cleaned=jobs.Count(j=>j.Finish<=Tick),
            cafe=Cleaned("cafe"),exit=Cleaned("exit"),position=XYZ(Position),target=job==null?(uint?)null:SpillId(job.Key),
            route=job?.Path.Skip(1+(int)((Tick-job.Start)/Speed)).Select(p=>XYZ(P(p))).ToArray()??[],
            search=new{algorithm=solver.Id,expanded=job?.Expanded??0},history=History(),
            source=Washing?"code/Art.cs#Robot":"code/Arcade.cs#Plan"};
    }
    public static void CheckRoute()
    {
        foreach(string nav in new[]{"astar","bfs"})
        foreach(string first in new[]{"exit","cafe"})
        {
            var game=new Arcade {solver=GridNavigation.Create(nav)};
            var plan=game.Plan(first,ReadyAt);
            if(plan[0].Key!=first||plan[1].Key==first||plan.Any(j=>j.Path.Any(c=>!Walkable(c.X,c.Z))))
                throw new InvalidDataException("Invalid route");
        }
    }
}
