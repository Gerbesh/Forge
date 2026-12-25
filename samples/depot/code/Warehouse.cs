using System.Numerics;
using Forge;
namespace Depot;

public sealed class Warehouse : IGame
{
    World world = World.Create();
    string navigation = "bfs";
    public Warehouse() {}
    public Warehouse(string navigation) { this.navigation = navigation; }
    public GameInfo Info { get; } = new("Депо 07",7,18,2,new(new(0,.6f,0),new(8,16,24),21.1f),"Передайте посылку на выдачу 02");
    public IReadOnlyList<ActionSpec> Actions { get; } = [
        new("dispatch","Отправить курьера","D"), new("clear","Освободить проход","C"),
        new("block","Перекрыть проход","B"), new("move","Переставить ящик","",true)];
    public long Tick=>world.Tick;
    public void Start(int seed)=>world=World.Create(seed,navigation);
    public void Step(long tick)=>world.Step(tick);
    public void Apply(Input input)=>world.Command(input.Action,input.X,input.Z);
    public byte[] Save()=>world.Save();
    public void Restore(byte[] snapshot)=>world=World.Restore(snapshot,navigation);
    public string Hash()=>world.Hash();
    public object Inspect(uint id)=>PickCell(id) is Cell c ? new {id,kind="floor",position=new[]{c.X,0,c.Z},free=world.CanPlace(c.X,c.Z)} :
        id>=2000 ? new {id,kind="scenery"} : world.Inspect(id);
    public Vertex[] Triangles(uint selected)=>Scene.Build(world,selected);
    public Cell? PickCell(uint id)=>id is >=1000 and <1153 ? new((int)(id-1000)%17-8,(int)(id-1000)/17-4):null;
    public Input? Place(Cell c)=>world.CanPlace(c.X,c.Z) ? new("move",c.X,c.Z):null;
    public string Label(uint id)=>id switch {
        0=>"Склад",1=>"Приёмка 01",2=>"Выдача 02",7=>"Курьер №7",18=>"Ящик №18",
        >=100 and <=252=>"Стеллаж",>=1000 and <1153=>"Клетка пола",_=>"Оборудование"};
    public string Status=>world.State switch {
        "Idle"=>"Ждёт заказа", "Blocked"=>"Путь перекрыт", "Delivered"=>"Доставлено",
        _=>world.Carrying?"Несёт посылку":"Идёт за посылкой" };
    public string Hint=>world.State switch {
        "Idle"=>"Отправьте курьера от приёмки к выдаче.",
        "Blocked"=>"Уберите ящик №18. Выберите его и укажите свободную клетку.",
        "Delivered"=>"Заказ на выдаче. Можно начать следующую доставку.",
        _=>"Выберите курьера, чтобы увидеть его цель."};
    public int Score=>world.Delivered;
    public bool Active=>world.Moving;
    public bool Waiting=>world.State=="Blocked";
}
