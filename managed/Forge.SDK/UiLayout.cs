using System.Globalization;

namespace Forge.UI;

/// <summary>Logical lengths on the parent's main axis. A zero length shares space by Grow.</summary>
public sealed record UiNode(string Id, string Kind)
{
    public float Length { get; init; }
    public float Grow { get; init; } = 1;
    public float PadX { get; init; }
    public float PadY { get; init; }
    public float Gap { get; init; }
    public int Columns { get; init; } = 1;
    public string? Fill { get; init; }
    public float Radius { get; init; }
    public string? Color { get; init; }
    public float Size { get; init; } = 16;
    public bool Bold { get; init; }
    public string Align { get; init; } = "left";
    public bool Wrap { get; init; }
    public string? Text { get; init; }
    public string? Action { get; init; }
    public bool Enabled { get; init; } = true;
    public float Stroke { get; init; } = 2;
    public float[][] Lines { get; init; } = [];
    public UiNode[] Children { get; init; } = [];
}

public sealed record UiTemplate(int Schema, Dictionary<string,string> Theme, UiNode Root);

public readonly record struct UiRect(int X, int Y, int Width, int Height)
{
    public bool Contains(int x,int y) => x >= X && y >= Y && x-X < Width && y-Y < Height;
}

public sealed record UiElement(UiNode Node, UiRect Bounds, UiRect Content, string? Text, int? Fill, int? Color);

/// <summary>Physical, half-open pixel bounds shared by paint, input, inspection and accessibility.</summary>
public sealed class UiLayout
{
    readonly List<UiElement> items = [];
    readonly Dictionary<string,UiElement> actions = new(StringComparer.Ordinal);
    readonly HashSet<string> ids = new(StringComparer.Ordinal);
    int lineCount;
    readonly UiTemplate template;
    readonly IReadOnlyDictionary<string,string> values;
    readonly IReadOnlyDictionary<string,UiNode> slots;
    readonly Func<string,string> translate;
    public IReadOnlyList<UiElement> Elements => items;
    public IReadOnlyList<string> Focus { get; }
    public float Scale { get; }
    public int Width { get; }
    public int Height { get; }

    public UiLayout(UiTemplate template, int width, int height, float scale,
        IReadOnlyDictionary<string,string> values, Func<string,string> translate,
        IReadOnlyDictionary<string,UiNode> slots, IReadOnlyList<string> focus)
    {
        if (template.Schema != 1 || template.Theme is null || template.Root is null ||
            width is < 1 or > 4096 || height is < 1 or > 4096 || !(scale > 0 && scale <= 16))
            throw new InvalidDataException("Invalid UI template, size or scale");
        (this.template,Width,Height,Scale,this.values,this.translate,this.slots) =
            (template,width,height,scale,values,translate,slots);
        foreach (var (key,value) in template.Theme) Parse(value,key);
        Place(template.Root,0,0,width,height,0);
        if (focus.Count != actions.Count || !actions.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(focus))
            throw new InvalidDataException("UI focus must include each action exactly once");
        Focus = Array.AsReadOnly(focus.Where(key => actions[key].Node.Enabled).ToArray());
    }

    public string? Hit(int x, int y)
    {
        foreach (var id in Focus) if (actions[id].Bounds.Contains(x,y)) return id;
        return null;
    }

    public string? Move(string? current, int direction) => Move(Focus,current,direction);

    public static string? Move(IReadOnlyList<string> enabled,string? current,int direction)
    {
        if (enabled.Count==0) return null;
        for (int i=0;i<enabled.Count;i++)
            if (enabled[i]==current) return enabled[(i+Math.Sign(direction)+enabled.Count)%enabled.Count];
        return direction<0 ? enabled[^1] : enabled[0];
    }

    static int Parse(string value,string key)
    {
        if (value is not { Length:7 } || value[0]!='#' ||
            !int.TryParse(value.AsSpan(1),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out int rgb))
            throw new InvalidDataException($"Invalid UI color {key}");
        return rgb;
    }

    public int Paint(string key)
    {
        if (key.StartsWith('#')) return Parse(key,key);
        if (template.Theme.TryGetValue(key,out var color)) return Parse(color,key);
        throw new InvalidDataException($"Unknown UI color {key}");
    }

    string Bind(string key)
    {
        if (key.StartsWith('@')) return translate(key[1..]);
        if (!key.StartsWith('$')) return key;
        return values.TryGetValue(key[1..],out var s) ? s : throw new InvalidDataException($"Missing UI binding {key}");
    }

    static UiRect Rect(float x,float y,float right,float bottom)
    {
        int left = (int)MathF.Round(x), top = (int)MathF.Round(y);
        return new(left,top,(int)MathF.Round(right)-left,(int)MathF.Round(bottom)-top);
    }

    static bool Length(float n) => n is >= 0 and <= 10000;
    void Place(UiNode n,float x,float y,float right,float bottom,int depth)
    {
        if (n is null || depth>32 || ids.Count>=2048 || string.IsNullOrWhiteSpace(n.Id) || !ids.Add(n.Id))
            throw new InvalidDataException($"Duplicate, empty or excessive UI node {n?.Id}");
        InvalidDataException Invalid(string why) => new($"UI {n.Id}: {why}");
        if (!Length(n.Length) || !Length(n.Grow) || !Length(n.PadX) || !Length(n.PadY) ||
            !Length(n.Gap) || !Length(n.Radius) || n.Children is null || n.Lines is null)
            throw Invalid("invalid dimensions or children");
        var bounds = Rect(x,y,right,bottom);
        x+=n.PadX*Scale; y+=n.PadY*Scale; right-=n.PadX*Scale; bottom-=n.PadY*Scale;
        var area = Rect(x,y,right,bottom);
        if (area.Width<1 || area.Height<1) throw Invalid("content overflow");
        bool text = n.Kind is "text" or "button";
        bool container = n.Kind is "column" or "row" or "grid";
        if (!text && !container && n.Kind is not ("path" or "box" or "slot")) throw Invalid("unknown kind");
        if (container != (n.Children.Length>0) || text != (n.Text!=null) || (n.Kind=="button") != (n.Action!=null))
            throw Invalid("invalid children, text or action");
        if (n.Lines.Length>32768-lineCount) throw Invalid("excessive line count");
        lineCount+=n.Lines.Length;
        if ((n.Kind=="path") != (n.Lines.Length>0) ||
            n.Lines.Any(line=>line is not {Length:4} || line.Any(a=>!(a>=0 && a<=1))) ||
            !(n.Stroke>0 && n.Stroke<=128)) throw Invalid("invalid vector path");
        if (text && (!(n.Size>=6 && n.Size<=256) || n.Align is not ("left" or "right" or "center")))
            throw Invalid("invalid type style");
        var item = new UiElement(n,bounds,area,text?Bind(n.Text!):null,
            n.Fill==null?null:Paint(n.Fill),n.Color==null?null:Paint(n.Color));
        if ((text || n.Kind=="path") && !item.Color.HasValue) throw Invalid("missing foreground color");
        if (n.Action!=null && (string.IsNullOrWhiteSpace(n.Action) || string.IsNullOrWhiteSpace(item.Text) ||
            !actions.TryAdd(n.Action,item))) throw Invalid("invalid or duplicate button");
        items.Add(item);
        if (n.Kind=="slot")
        {
            if (!slots.TryGetValue(n.Id,out var child)) throw Invalid("missing slot");
            Place(child,x,y,right,bottom,depth+1);
        }
        if (!container) return;
        var children = n.Children;
        if (children.Length>2048 || children.Any(c=>c is null)) throw Invalid("invalid children");
        float gap = n.Gap*Scale;
        if (n.Kind=="grid")
        {
            if (n.Columns is <1 or >256) throw Invalid("invalid grid columns");
            int rows = (children.Length+n.Columns-1)/n.Columns;
            float dx = (right-x+gap)/n.Columns, dy = (bottom-y+gap)/rows;
            for (int i=0;i<children.Length;i++)
            {
                float a=x+(i%n.Columns)*dx, b=y+(i/n.Columns)*dy;
                Place(children[i],a,b,a+dx-gap,b+dy-gap,depth+1);
            }
            return;
        }
        bool row = n.Kind=="row";
        float cursor = row?x:y;
        float room = (row?right:bottom)-cursor - (children.Length-1)*gap - children.Sum(c=>c.Length)*Scale;
        float growth = children.Where(c=>c.Length==0).Sum(c=>c.Grow);
        if (!(room>=-.001f)) throw Invalid("children overflow");
        foreach (var c in children)
        {
            float end = cursor + (c.Length==0 ? growth>0 ? room*c.Grow/growth : 0 : c.Length*Scale);
            if (row) Place(c,cursor,y,end,bottom,depth+1);
            else Place(c,x,cursor,right,end,depth+1);
            cursor=end+gap;
        }
    }
}
