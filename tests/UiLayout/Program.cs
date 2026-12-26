using Forge;
using Forge.UI;

static void Check(bool ok, string error)
{
    if (!ok) throw new InvalidOperationException(error);
}
static void Reject(Func<UiLayout> input,string reason)
{
    try { input(); throw new InvalidOperationException("Accepted "+reason); }
    catch (InvalidDataException e) when (e.Message.Contains(reason)) {}
}

var text = new UiNode("name","text"){Text="$person", Color="ink",Grow=2};
var header = new UiNode("head","row")
{
    Length=60,Children=[new("title","text"){ Text="@title",Color="ink" },text]
};
UiNode Button(string id,bool enabled=true) => new(id,"button")
{
    Text=id,Action=id,Enabled=enabled,Fill="#0077DD",Color="ink",Radius=6
};
var cards = new UiNode("cells","grid")
{
    Gap=10,Columns=2,Children=[Button("a"),Button("b",false),Button("c"),Button("d")]
};
var root = new UiNode("frame","column")
{
    PadX=10,PadY=10,Gap=10,Fill="#08111D",
    Children=[header,new("main","slot")]
};
UiLayout Build(int w,int h,UiNode? node=null,string[]? focus=null) =>
    new(new(1,new(){{"ink","#FFFFFF"}},node??root),w,h,Math.Min(w/1920f,h/1080f),
        new Dictionary<string,string>{{"person","Юля"}}, key=>key=="title"?"Курьер":throw new Exception(),
        new Dictionary<string,UiNode>{{"main",cards}},focus??["c","b","a","d"]);

foreach(var (w,h) in new[]{ (1920,1080),(2560,1440) })
{
    var frame=Build(w,h);
    UiElement Read(string key)=>frame.Elements.Single(e=>e.Node.Id==key);
    Check(Read("title").Text=="Курьер" && Read("name").Text=="Юля", "bindings");
    Check(Math.Abs(Read("title").Bounds.Width*2-Read("name").Bounds.Width)<=1, "flex ratio");
    Check(frame.Focus.SequenceEqual(new[]{"c","a","d"}), "focus includes disabled action");
    Check(frame.Move(null,1)=="c" && frame.Move("c",-1)=="d" && frame.Move("d",1)=="c", "cycle");
    foreach (var id in new[]{"a","b","c","d"})
    {
        var box=Read(id).Bounds;
        var active=id=="b"?null:id;
        Check(frame.Hit(box.X,box.Y)==active &&
            frame.Hit(box.X+box.Width-1,box.Y+box.Height-1)==active &&
            frame.Hit(box.X+box.Width,box.Y)==null, "hit "+id);
    }
    Check(Read("a").Bounds.X==Read("c").Bounds.X && Read("d").Bounds.Y==Read("c").Bounds.Y, "grid");
    if (args.Contains("--render"))
    {
        var gpu=new UiRenderer();
        var mask=new byte[w*h];
        var pixels=new byte[mask.Length*4];
        gpu.Render(frame,mask,pixels);
        var original=pixels.ToArray();
        gpu.Render(frame,mask,pixels,"c");
        int changed=0;
        var box=Read("c").Bounds;
        for(int p=0;p<pixels.Length;p++)
            if(original[p]!=pixels[p])
            {
                Check(box.Contains(p/4%w,p/4/w),"focus outside button");
                changed++;
            }
        Check(changed>2000,"missing focus");
    }
}
UiLayout Make(UiNode node)=>Build(1920,1080,node);
Reject(()=>Build(1920,1080,focus:["a","a","d","c"]),"focus");
Reject(()=>Make(header with {Children=[text,text]}),"Duplicate");
Reject(()=>Make(text with { Text="$unknown" }),"binding");
Reject(()=>Make(root with { PadY=800 }),"overflow");
Reject(()=>Make(header with { Children=[text with { Length=1921 }] }),"overflow");
Reject(()=>Make(cards with { Columns=0 }),"columns");
Reject(()=>Make(new("bad","path"){Lines=[[0,0,1.1f,0]]}),"path");
Console.WriteLine("UI layout, grid, input, focus, bindings and rejection checks passed");
