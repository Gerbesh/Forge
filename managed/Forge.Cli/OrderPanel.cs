using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Forge.UI;

namespace Forge;

internal sealed partial class OrderPanel : IDisposable
{
    readonly UiRenderer renderer=new();
    Bitmap? layer;
    internal Bitmap Image=>layer ?? throw new InvalidOperationException("Missing panel surface");
    ActionSpec[] previousActions=[];
    (StudioDesign Design,PanelState State,float Scale,string? Focus)? key;
    internal UiLayout Layout { get; private set; } = null!;

    internal static void Validate(StudioDesign design,IGame game,Dictionary<string,string> labels)
    {
        var actions=game.Actions.Where(a=>design.Card.Actions.Contains(a.Id))
            .Select(a=>a with {Title=labels[a.Id]}).ToArray();
        using var sample=new Bitmap(1,1);
        using var g=Graphics.FromImage(sample);
        foreach (float scale in new[]{1920/1440f,2560/1440f})
        {
            var state=new PanelState(labels["goal"],labels.GetValueOrDefault("actor",""),labels["delivered"],
                labels.GetValueOrDefault("tip.idle",""),1,false,labels["object"]+"  ·  ID 7","",0);
            var layout=Bind(design,state,scale,actions,k=>labels[k]);
            Text(g,layout,false);
            // Exercise every translation at its own bound node, including strings not in the current world.
            foreach (var e in layout.Elements)
            {
                IEnumerable<string> alternatives=e.Node.Text switch
                {
                    "$label"=>["actor","cargo","pickup","desk","rack","floor","scenery","world"],
                    "$status"=>["idle","blocked","carrying","collect","delivered"],
                    "$hint"=>labels.Keys.Where(k=>k.StartsWith("tip.",StringComparison.Ordinal)),
                    "$details"=>["object","obstacle","target"],
                    _=>[]
                };
                foreach (string key in alternatives.Where(labels.ContainsKey))
                {
                    string value=labels[key]+(e.Node.Text=="$details"?"  ·  ID 1152":"");
                    DrawText(g,layout,e with { Text=value },false,true);
                }
            }
        }
    }

    static void Text(Graphics g,UiLayout layout,bool paint,bool strict=true)
    {
        g.TextRenderingHint=TextRenderingHint.AntiAlias;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        foreach (var e in layout.Elements) DrawText(g,layout,e,paint,strict);
    }

    static void DrawText(Graphics g,UiLayout layout,UiElement e,bool paint,bool strict)
    {
        if (string.IsNullOrEmpty(e.Text)) return;
        var n=e.Node;
        var r=e.Content;
        using var font=new Font("Segoe UI",n.Size*layout.Scale,
            n.Bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel);
        using var sf=new StringFormat(StringFormat.GenericDefault)
        {
            FormatFlags=n.Wrap ? 0 : StringFormatFlags.NoWrap,
            Trimming=StringTrimming.EllipsisCharacter,
            Alignment=n.Align switch { "center"=>StringAlignment.Center,"right"=>StringAlignment.Far,_=>StringAlignment.Near },
            LineAlignment=StringAlignment.Center
        };
        if (strict)
        {
            var size=g.MeasureString(e.Text,font,new SizeF(n.Wrap?r.Width:10000,10000),sf,out int chars,out _);
            if (chars!=e.Text.Length || size.Width>r.Width+.1f || size.Height>r.Height+.1f)
                throw new InvalidDataException($"UI {n.Id} text overflow ({size.Width:F0}x{size.Height:F0} in {r.Width}x{r.Height})");
        }
        if (paint)
        {
            // Outlines avoid run-dependent glyph hints inherited from the host graphics cache.
            using var glyph=new GraphicsPath();
            using var family=font.FontFamily;
            glyph.AddString(e.Text,family,(int)font.Style,font.Size,new RectangleF(r.X,r.Y,r.Width,r.Height),sf);
            g.FillPath(Brushes.White,glyph);
        }
    }

    internal unsafe Bitmap Paint(StudioDesign design,PanelState state,float scale,string? focus,IReadOnlyList<ActionSpec> actions,bool strict=true)
    {
        if (!strict && layer!=null && key==(design,state,scale,focus) && previousActions.SequenceEqual(actions)) return layer;
        var layout=Bind(design,state,scale,actions,design.Text);
        var result=PaintLayout(layout,focus,strict,layout.Paint("warning"));
        previousActions=actions.ToArray();
        key=(design,state,scale,focus);
        return result;
    }

    internal unsafe Bitmap PaintLayout(UiLayout layout,string? focus,bool strict=false,int focusColor=0xffb05d)
    {
        using var glyphs=new Bitmap(layout.Width,layout.Height,PixelFormat.Format32bppArgb);
        using (var g=Graphics.FromImage(glyphs))
        {
            g.Clear(Color.Black);
            Text(g,layout,true,strict);
        }
        var rect=new Rectangle(0,0,layout.Width,layout.Height);
        byte[] coverage=new byte[layout.Width*layout.Height];
        var src=glyphs.LockBits(rect,ImageLockMode.ReadOnly,glyphs.PixelFormat);
        try
        {
            for(int y=0;y<layout.Height;y++)
            {
                var row=(byte*)src.Scan0+y*src.Stride;
                for(int x=0;x<layout.Width;x++) coverage[y*layout.Width+x]=row[4*x+1];
            }
        }
        finally { glyphs.UnlockBits(src); }
        var next=new Bitmap(layout.Width,layout.Height,PixelFormat.Format32bppPArgb);
        try
        {
            var dst=next.LockBits(rect,ImageLockMode.WriteOnly,next.PixelFormat);
            try
            {
                if (dst.Stride!=4*layout.Width) throw new InvalidOperationException("Unexpected order panel pitch");
                renderer.Render(layout,coverage,new Span<byte>((void*)dst.Scan0,layout.Height*dst.Stride),
                    focus,focusColor);
            }
            finally { next.UnlockBits(dst); }
        }
        catch { next.Dispose(); throw; }
        layer?.Dispose();
        key=null;
        Layout=layout;
        return layer=next;
    }

    public void Dispose() => layer?.Dispose();

#if !PLAYER
    sealed record Fixture(string Label,string Status,string Hint,int Delivered,string[] Disabled,bool Waiting,
        string Detail,int Id,string Source);
    sealed record Dataset(Dictionary<string,string> Keys,Dictionary<string,Fixture> States);

    internal static object Preview(string root,Args args)
    {
        var design=new StudioDesign(root,Preferences.From(args));
        var options=new JsonSerializerOptions(Wire.Json)
        {
            UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties=false,RespectRequiredConstructorParameters=true,RespectNullableAnnotations=true
        };
        string path=args.Get("data")??Path.Combine(root,"fixtures","order.json");
        var data=JsonSerializer.Deserialize<Dataset>(File.ReadAllBytes(path),options)
            ?? throw new InvalidDataException("Expected UI fixture");
        string name=Check.Id(args.Get("state")??"idle");
        if (!data.States.TryGetValue(name,out var f)) throw new InvalidDataException("Unknown UI state "+name);
        var ids=design.Card.Actions;
        if (!ids.ToHashSet().SetEquals(data.Keys.Keys) || f.Disabled.Any(id=>!ids.Contains(id)))
            throw new InvalidDataException("UI fixture does not match actions");
        int disabled=0;
        var actions=ids.Select((id,i)=>
        {
            if (f.Disabled.Contains(id)) disabled|=1<<i;
            return new ActionSpec(id,design.Text(id),data.Keys[id]);
        }).ToArray();
        var state=new PanelState(design.Text("goal"),design.Text(f.Label),design.Text(f.Status),design.Text(f.Hint),
            f.Delivered,f.Waiting,design.Text(f.Detail)+"  ·  ID "+f.Id,f.Source,disabled);
        int width=args.Int("width",1920),height=args.Int("height",1080);
        if (width is <960 or >4096 || height is <540 or >2160) throw new ArgumentException("Unsupported preview size");
        float scale=Math.Min(width/1440f,height/810f);
        using var panel=new OrderPanel();
        string? focus=args.Get("focus");
        using var image=new Bitmap(width,height);
        using (var g=Graphics.FromImage(image))
        {
            g.Clear(Color.FromArgb(0x14,0x25,0x31));
            var bitmap=panel.Paint(design,state,scale,focus,actions);
            g.DrawImageUnscaled(bitmap,(width-bitmap.Width)/2,(height-bitmap.Height)/2);
        }
        string output=Path.GetFullPath(args.Get("output")??Path.Combine(root,".forge","ui",
            $"{name}-{design.Locale}-{width}x{height}.png"));
        if (!output.EndsWith(".png",StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Expected .png output");
        using var stream=new MemoryStream();
        image.Save(stream,ImageFormat.Png);
        Wire.Atomic(output,stream.ToArray());
        var layout=panel.Layout;
        int x=(width-layout.Width)/2, y=(height-layout.Height)/2;
        return new { png=output,width,height,state=name,design.Locale,device=View.Device,
            focus,order=layout.Focus,origin=new{x,y},elements=layout.Elements.Select(e=>new
            {
                e.Node.Id,e.Node.Kind,e.Text,e.Node.Action,e.Node.Enabled,
                bounds=new {x=e.Bounds.X+x,y=e.Bounds.Y+y,width=e.Bounds.Width,height=e.Bounds.Height}
            }) };
    }
#endif
}
