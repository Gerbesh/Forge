using Forge;
using System.Text.Json;

namespace Coast;

public sealed partial class Service : IGame, ISampledScene, IProgressTrack
{
    const int Capacity=32, Deadline=310, Segment=80, Width=24, Districts=64;
    enum Phase { Ready, Boarding, Rolling, Choice, Pier }
    sealed record Log(long Tick,int Order,string Action,int[] From);
    sealed record State(int Schema=1, long Tick=0, int Origin=0, int Station=0, int Elapsed=0, int Riders=0,
        int Taken=0, Phase Stage=Phase.Ready, int Progress=0, Log[]? Events=null);
    State s=new();
    GameContent data=null!;
    string T(string key)=>data.Text(key);
    public void Configure(GameContent content)
    {
        data=content;
        var archive=content.Resource("worlds/coast.fpg",path=>new PageArchive(path));
        if (archive.Count!=Districts) throw new InvalidDataException("Expected 64 coastal districts");
        scenery=new PageCache<(int Index,int Lod),Block>(7,k=>Build(archive.Read(k.Index),k.Index,k.Lod));
    }

    public GameInfo Info=>new(T("title"),71,72,73,new(new(0,1.3f,0),new(7,17,24),27f),T("goal"));
    public IReadOnlyList<string> Milestones=>[T("start"),T("market"),T("park"),T("pier")];
    public float Progress=>(s.Station+Fraction)/3;
    public string TrackCaption=>T("track")+(1+Index((int)MathF.Floor(Distance/Width+.5f)))+"   /   "+T("seats")+" "+Onboard+" / 32";
    public IReadOnlyList<ActionSpec> Actions=>[new("depart",T("depart"),"D"),new("board",T("board"),"G"),new("pass",T("pass"),"X")];
    public long Tick=>s.Tick;
    public bool Active=>s.Stage is Phase.Boarding or Phase.Rolling;
    public bool Waiting=>s.Stage==Phase.Choice;
    bool OnTime=>s.Elapsed<=Deadline;
    int AtStop=>s.Station switch {0=>12,1=>7,2=>14,_=>0};
    int Duration=>s.Station==0?20:40;
    int GettingOn=>s.Stage==Phase.Boarding ? Math.Min(Capacity-s.Riders,AtStop)*s.Progress/Duration : 0;
    int Onboard=>s.Riders+GettingOn;
    public int Score=>s.Stage==Phase.Pier && OnTime ? s.Riders : 0;
    public string Status=>T(s.Stage switch {Phase.Ready=>"idle",Phase.Choice=>"waiting",Phase.Boarding=>"boarding",
        Phase.Rolling=>"riding",_=>OnTime?"arrived":"missed"}) +
        (s.Stage==Phase.Ready?"": "  ·  "+((s.Elapsed/20.0).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture)+" / 15.5")
          .Replace('.', data.Locale=="ru"?',':'.'));
    public string Hint=>T("tip."+(s.Stage switch {Phase.Ready=>"idle", Phase.Choice=>s.Station==1?"first":"next",
        Phase.Pier=>OnTime?"arrived":"missed",_=>"riding"}));
    public string Label(uint id)=>id==71?$"{T("actor")}  ·  {Onboard}/32":
        T(id switch {72=>"cargo",73=>"pier",>=10000 and <16400=>"passenger",_=>"world"});
    public Cell? PickCell(uint id)=>null;
    public Input? Place(Cell cell)=>null;
    public bool CanApply(string id)=>id switch {
        "depart"=>s.Stage is Phase.Ready or Phase.Pier, "board" or "pass"=>Waiting,_=>false};
    public void Start(int seed) { s=new(); Record("Ready"); }
    void Record(string action)
    {
        var old=s.Events??[];
        s=s with {Events=[..old,new(s.Tick,old.Length,action,[s.Station,0,0])]};
    }
    public void Apply(Input input)
    {
        if(!CanApply(input.Action)) throw new InvalidOperationException(T("busy"));
        if(input.Action=="depart")
            s=new(Tick:s.Tick,Origin:Index(s.Origin+s.Station),Stage:Phase.Boarding);
        else s=s with { Stage=input.Action=="board"?Phase.Boarding:Phase.Rolling };
        Record(s.Stage==Phase.Rolling?"Dispatched":"Collected");
    }

    public void Step(long tick)
    {
        if(tick<Tick) throw new ArgumentOutOfRangeException(nameof(tick));
        while(Tick<tick && Active)
        {
            bool boarding=s.Stage==Phase.Boarding;
            int duration=boarding?Duration:Segment;
            int delta=(int)Math.Min(tick-Tick,duration-s.Progress);
            s=s with {Tick=Tick+delta,Progress=s.Progress+delta,Elapsed=s.Elapsed+delta};
            if(s.Progress<duration) break;
            if(boarding)
            {
                s=s with {Stage=Phase.Rolling,Riders=Onboard,Taken=GettingOn,Progress=0};
                Record("Dispatched");
            }
            else
            {
                bool end=s.Station==2;
                s=s with { Station=s.Station+1, Stage=end?Phase.Pier:Phase.Choice, Progress=0,
                    Taken=0 };
                if(end) Record(OnTime?"Delivered":"Missed");
            }
        }
        // The schedule is suspended while a choice is open, including during headless replay.
        if (Tick<tick) s=s with {Tick=tick};
    }
    int Boarded(int district)
    {
        int relative=Index(district-s.Origin);
        if(relative==s.Station) return s.Stage==Phase.Boarding?GettingOn:s.Taken;
        if(relative>=s.Station) return 0;
        if(relative==0) return 12;
        bool first=s.Events?.Any(e=>e.Action=="Collected"&&e.From[0]==1)==true;
        if(relative==1)return first?7:0;
        return s.Riders-12-(first?7:0);
    }
    static int Index(int value)=>(value%Districts+Districts)%Districts;
    float Fraction => Travel(0);
    float Travel(float fraction)
    {
        float u=s.Stage==Phase.Rolling?(s.Progress+fraction)/Segment:0;
        return u*u*(3-2*u);
    }
    float Distance=>(s.Origin+s.Station+Fraction)*Width;
    public byte[] Save()=>JsonSerializer.SerializeToUtf8Bytes(s);
    public string Hash()=>Wire.Digest(Save());
    public void Restore(byte[] snapshot)
    {
        var n=JsonSerializer.Deserialize<State>(snapshot)??throw new InvalidDataException("Missing service");
        if(n.Schema!=1 || n.Tick<0 || !Enum.IsDefined(n.Stage) || n.Origin is <0 or >=Districts ||
           n.Station is <0 or >3 || (n.Station==3)!=(n.Stage==Phase.Pier) || n.Riders is <0 or >Capacity ||
           n.Elapsed is <0 or >340 || n.Elapsed>n.Tick || n.Taken is <0 or >14 || n.Taken>n.Riders ||
           n.Events is not {Length:>0 and <=8} || n.Events.Any(e=>e is null || e.From is not {Length:3} || e.Tick<0 || e.Tick>n.Tick) ||
           n.Progress<0 || n.Progress>=(n.Stage switch {Phase.Boarding=>n.Station==0?20:40,Phase.Rolling=>Segment,_=>1}))
            throw new InvalidDataException("Invalid Line 8 snapshot");
        s=n;
    }
    public object Inspect(uint id)
    {
        if(id is >=10000 and <16400)
        {
            int district=((int)id-10000)/100, rider=(int)id%100;
            return new {id,kind="traveler",district,rider,deck=rider>=18?2:1, tick=Tick,source="code/Coast.cs#Crowd"};
        }
        return new {id,kind=id switch {0=>"world",71=>"tram",72=>"platform",73=>"pier",_=>"district"},
            tick=Tick,state=s.Stage.ToString(),score=Score,passengers=Onboard,capacity=Capacity,station=s.Station,
            queued=Waiting?AtStop:0, district=1+Index((int)MathF.Floor(Distance/Width+.5f)), metres=Distance%(Districts*Width),
            elapsedTicks=s.Elapsed,deadline=Deadline,departed=s.Stage==Phase.Pier&&!OnTime,target=73,
            position=new[]{5.4f,1.29f,.9f},route=s.Stage==Phase.Pier?Array.Empty<float[]>():
                Enumerable.Range(0,7).Select(k=>new[]{6.15f+k*1.35f,1.29f,.9f}).ToArray(),
            history=s.Events,source="code/Service.cs#Step"};
    }
}
