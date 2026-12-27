using Coast;
using Forge;
using System.Runtime.InteropServices;
using System.Text.Json;

static void Check(bool ok,string field)
{
    if (!ok) throw new Exception(field);
}
static void Invalid(Action action)
{
    try {action();}
    catch(InvalidDataException){return;}
    throw new Exception("Invalid data accepted");
}

var root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../samples/line"));
var labels=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllBytes(Path.Combine(root,"localization/en.json")))!;
var game=new Service();
game.Configure(new(root,"bfs","en",labels));
game.Start(42);
var visited=new HashSet<int>();
var highWater=0;
long fetch=0,evict=0;
int peakPeople=0, peakTriangles=0;
string Frame(int lod=0)
{
    var hash=game.Hash();
    var slice=game.BuildFrame(0,lod,lod==0?27:42);
    var m=JsonSerializer.SerializeToElement(slice.Metrics,Wire.Json);
    var resident=m.GetProperty("resident").GetInt32();
    highWater=Math.Max(highWater,resident);
    peakPeople=Math.Max(peakPeople,m.GetProperty("people").GetInt32());
    peakTriangles=Math.Max(peakTriangles,slice.Count/3);
    fetch=m.GetProperty("prefetchUses").GetInt64();
    evict=m.GetProperty("evictions").GetInt64();
    Check(resident<=7 && m.GetProperty("proxies").GetInt32()>= (lod==1?3:0),"cache or HLOD");
    visited.Add(m.GetProperty("center").GetInt32());
    Check(game.Hash()==hash && slice.Count>0 && slice.Count%3==0,"render altered world");
    return Wire.Digest(MemoryMarshal.AsBytes(slice.Buffer.AsSpan(0,slice.Count)).ToArray());
}
void Move(string action,int ticks)
{
    Check(game.CanApply(action),action);
    game.Apply(new(action));
    game.Step(game.Tick+ticks);
}
Move("depart",60);
var crossing=game.Save();
var original=Frame();
// At tick 60 the tram is halfway between the first two stations.
// The quayside moves smoothly under a fixed camera, without simulation steps.
float Quay(float fraction)
{
    var frame=game.SampleFrame(0,0,27,fraction);
    for(int i=0;i<frame.Count;i++)
        if(frame.Buffer[i].Id==101)return frame.Buffer[i].Position.X;
    throw new Exception("missing station");
}
float left=Quay(0),third=Quay(1f/3),half=Quay(.5f),twoThirds=Quay(2f/3);
Check(left>third && third>half && half>twoThirds && Math.Abs(half-left+.225f)<.001f,"fractional travel");
Check(Quay(.5f)==half && game.Save().SequenceEqual(crossing) && Frame()==original,"sampling altered state");
game.Step(61);
Check(Quay(0)<twoThirds && Math.Abs((left+Quay(0))*.5f-half)<.001f,"motion across tick");
game.Step(100);
var fork=game.Save();
Check(game.Waiting,"first stop");
Check(Quay(.5f)==Quay(0) && game.Save().SequenceEqual(fork),"animation advanced at station");
Move("board",120);
Move("board",120);
Check(game.Score==0 && !game.Active,"missed ferry");
game.Restore(fork);
Move("board",120);
Move("pass",80);
Check(game.Score==19,"first group");
game.Restore(fork);
Move("pass",80);
Move("board",120);
Check(game.Score==26,"second group");
game.Start(42);
for(int run=0;run<23;run++)
{
    Move("depart",100); Frame();
    Move("pass",80); Frame();
    Move("board",120); Frame();
    if(run%5==1)Frame(1);
    Check(game.Score==26,"route result");
}
Check(visited.Count==64 && evict>64 && fetch>0,"ring or prefetch");
game.Restore(crossing);
Check(Frame()==original,"cold seek did not recreate geometry");
game.Step(100);
Check(game.Save().SequenceEqual(fork),"restored tram diverged");

var cache=new PageCache<int,string>(2,k=>k==3?throw new InvalidDataException():k.ToString());
cache.Get(1); cache.Get(2); cache.Get(1);
cache.Prefetch(3); Invalid(()=>cache.Get(3));
Check(cache.Count==2 && cache.Get(2)=="2" && cache.Loads==2 && cache.Evictions==0,"failed load evicted a valid entry");
var scratch=Path.GetTempFileName();
try
{
    var bytes=File.ReadAllBytes(Path.Combine(root,"worlds/coast.fpg"));
    File.WriteAllBytes(scratch,bytes);
    var pages=new PageArchive(scratch);
    bytes[^1]^=1;
    File.WriteAllBytes(scratch,bytes);
    Check(pages.Read(0).Length==192,"page isolation");
    Invalid(()=>pages.Read(63));
    File.WriteAllBytes(scratch,bytes[..^1]);
    Invalid(()=>new PageArchive(scratch));
}
finally {File.Delete(scratch);}
Console.WriteLine(JsonSerializer.Serialize(new{sectors=visited.Count,highWater,peakPeople,peakTriangles,fetch,evict,coldSeek=true},Wire.Json));
