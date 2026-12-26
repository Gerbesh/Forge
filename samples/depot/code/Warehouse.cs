using Forge;
using System.Text.Json;
namespace Depot;

public sealed class Warehouse : IGame, IGridRouteEditor
{
    World world = World.Create();
    string navigation = "bfs";
    StaticMesh? rack;
    CourierStyle style = CourierStyle.Default;
    GameContent? content;
    public Warehouse() {}
    public Warehouse(string navigation) { this.navigation = navigation; }
    string T(string key, string fallback) => content?.Text(key) ?? fallback;
    public void Configure(GameContent data)
    {
        content = data;
        navigation = data.Navigation;
        style = CourierStyle.Load(data);
        rack = data.Resource("assets/rack", StaticMesh.Load);
        if (rack.Size.X > 1 || rack.Size.Z > 1 || rack.LevelCount < 2)
            throw new InvalidDataException("Rack exceeds the grid or has no far LOD");
        if (rack.InteractionPoints.Count == 0 || rack.InteractionPoints.Values.Any(p =>
            p.Y != 0 || p.X != MathF.Round(p.X) || p.Z != MathF.Round(p.Z) || MathF.Abs(p.X)+MathF.Abs(p.Z) != 1))
            throw new InvalidDataException("Rack interactions must be on adjacent floor cells");
    }
    public GameInfo Info => new(T("title","Депо 07"),7,18,2,new(new(0,.6f,0),new(8,16,24),21.1f),T("goal","Передайте посылку на выдачу 02"));
    public IReadOnlyList<ActionSpec> Actions => [
        new("dispatch",T("dispatch","Отправить курьера"),"D"), new("clear",T("clear","Освободить проход"),"C"),
        new("block",T("block","Перекрыть проход"),"B"), new("move",T("move","Переставить ящик"),"",true),
        new(RouteAction,T("via","Задать маршрут"),"") { TakesPath=true }];
    public string RouteAction => "route";
    public RoutePreview PreviewRoute(IReadOnlyList<Cell> via)
    {
        // Preview the actual game command in a disposable copy, including the committed stride.
        var copy=World.Restore(world.Save(),navigation);
        copy.SetRoute(GridRoute.Read(GridRoute.Create(RouteAction,via)));
        return copy.Preview();
    }
    public long Tick=>world.Tick;
    public bool CanApply(string id)=>id!="dispatch" || !Active&&!Waiting;
    public void Start(int seed)=>world=World.Create(seed,navigation);
    public void Step(long tick)=>world.Step(tick);
    public void Apply(Input input)
    {
        if(input.Action=="dispatch"&&(Active||Waiting))throw new InvalidOperationException(T("busy","У курьера уже есть заказ."));
        if (input.Action==RouteAction) world.SetRoute(GridRoute.Read(input));
        else world.Command(input.Action,input.X,input.Z);
    }
    public byte[] Save()=>world.Save();
    public void Restore(byte[] snapshot)=>world=World.Restore(snapshot,navigation);
    public string Hash()=>world.Hash();
    public object Inspect(uint id)
    {
        if(id==7)
        {
            var actor=JsonSerializer.SerializeToNode(world.Inspect(id),Wire.Json)!.AsObject();
            actor["pose"]=JsonSerializer.SerializeToNode(CourierPose.Sample(world,style.Motion).Describe(Tick),Wire.Json);
            if(style.Skin is { } skin)
                actor["skin"]=JsonSerializer.SerializeToNode(skin.Describe(world),Wire.Json);
            return actor;
        }
        if(PickCell(id) is Cell c) return new {id,kind="floor",position=new[]{c.X,0,c.Z},free=world.CanPlace(c.X,c.Z)};
        if(id>=2000) return new {id,kind="scenery"};
        if(rack!=null && id is >=100 and <=252)
        {
            foreach(var wall in world.Walls)
            {
                if(World.WallId(wall.X,wall.Z)!=id)continue;
                var access=rack.InteractionPoints.Select(k=>{
                    int x=wall.X+(int)k.Value.X, z=wall.Z+(int)k.Value.Z;
                    var probe=world.ProbeApproach(x,z);
                    return new {name=k.Key,x,z,probe.Free,probe.Reachable,probe.Steps};
                });
                return new { id,kind="rack",position=new[]{wall.X,0,wall.Z},source="code/SimulationNavigation.cs#IsRack", access,
                    model=new { rack.Source, rack.SourceSha256,rack.GeometrySha256, rack.ReviewStatus, rack.LevelCount,
                        size = new[]{rack.Size.X,rack.Size.Y,rack.Size.Z}, triangles = new[]{rack.TrianglesAt(0),rack.TrianglesAt(1)} } };
            }
        }
        return world.Inspect(id);
    }
    public Vertex[] Triangles(uint selected)=>Triangles(selected,0);
    public Vertex[] Triangles(uint selected,int lod)=>Scene.Build(world,selected,rack,lod,style);
    public Cell? PickCell(uint id)=>id is >=1000 and <1153 ? new((int)(id-1000)%17-8,(int)(id-1000)/17-4):null;
    public Input? Place(Cell c)=>world.CanPlace(c.X,c.Z) ? new("move",c.X,c.Z):null;
    public string Label(uint id)=>id switch {
        0=>T("world","Склад"),1=>T("pickup","Приёмка 01"),2=>T("desk","Выдача 02"),7=>T("actor","Курьер №7"),18=>T("cargo","Ящик №18"),
        >=100 and <=252=>T("rack","Стеллаж"),>=1000 and <1153=>T("floor","Клетка пола"),_=>T("scenery","Оборудование")};
    public string Status=>world.State switch {
        "Idle"=>T("idle","Ждёт заказа"), "Blocked"=>T("blocked","Путь перекрыт"), "Delivered"=>T("delivered","Доставлено"),
        _=>world.Carrying?T("carrying","Несёт посылку"):T("collect","Идёт за посылкой") };
    public string Hint=>world.State switch {
        "Idle"=>T("tip.idle","Отправьте курьера от приёмки к выдаче."),
        "Blocked"=>T("tip.blocked","Уберите ящик №18."),
        "Delivered"=>T("tip.delivered","Заказ на выдаче. Можно начать следующую доставку."),
        _=>T("tip.walk","Выберите курьера, чтобы увидеть его цель.")};
    public int Score=>world.Delivered;
    public bool Active=>world.Moving;
    public bool Waiting=>world.State=="Blocked";
}
