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
    var contact=new UiContact();
    var start=Read("a").Bounds;
    string? startHit=frame.Hit(start.X,start.Y);
    Check(!contact.Begin(2,startHit,false) && !contact.Begin(2,null,true),"invalid tap");
    Check(contact.Begin(1,startHit,true) && !contact.Begin(2,"d",true),"capture");
    Check(contact.End(2,startHit)==null && contact.Owns(1),"different finger");
    contact.Cancel();
    Check(contact.End(1,startHit)==null && !contact.Owns(1),"cancel");
    Check(contact.Begin(1,startHit,true) && contact.End(1,"c")==null,"moved");
    Check(contact.Begin(1,startHit,true) && contact.End(1,null)==null,"disabled or released outside");
    Check(contact.Begin(1,startHit,true) &&
        contact.End(1,frame.Hit(start.X+start.Width-1,start.Y+start.Height-1))=="a" &&
        contact.End(1,startHit)==null,"single activation");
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
var pad=new UiGamepad();
void Press(UiButtons? sample,UiButtons expected=UiButtons.None) =>
    Check(pad.Read(sample)==expected,"controller "+sample);
Press(UiButtons.Confirm);
Press(UiButtons.None);
Press(UiButtons.Next,UiButtons.Next);
Press(UiButtons.Next);
Press(UiButtons.Next|UiButtons.Previous);
Press(UiButtons.None);
Press(UiButtons.Next|UiButtons.Confirm,UiButtons.Next);
Press(UiButtons.Confirm);
Press(UiButtons.None);
Press(UiButtons.Confirm,UiButtons.Confirm);
Press(UiButtons.Confirm);
Press(UiButtons.Back|UiButtons.Confirm,UiButtons.Back);
Press(UiButtons.Back);
Press(null);
Press(UiButtons.Previous);
Press(UiButtons.None);
Press(UiButtons.Previous,UiButtons.Previous);
Check(UiLayout.Move(["a","c"],"b",-1)=="c" && UiLayout.Move([],null,1)==null,"focus after disabling");
Console.WriteLine("UI layout, grid, touch, controller edges, focus, bindings and rejection checks passed");
