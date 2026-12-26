using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Forge;

/// <summary>Top-left in output pixels. Right and bottom edges are exclusive.</summary>
public readonly record struct FrameBox(int X, int Y, int Width, int Height);
public sealed record ObjectHit(uint Id, string? Entity, string? Kind, string? State, FramePoint Point, FrameBox Visible);
public sealed record ControlHit(int Index, string Name, FramePoint Point, FrameBox Visible);

/// <summary>Point.Count counts all visible pixels of a hit within Bounds. Point itself is
/// a visible pixel closest to the centre of the selection. Totals include omitted hits.</summary>
public sealed record FrameSelection(FrameBox Bounds, int ObjectPixels, int UiPixels, int Background, int Unassigned,
    int TotalObjects, int TotalControls, ObjectHit[] Objects, ControlHit[] Controls);
public sealed record FrameRegion(string Frame, string Session, string Branch, long Tick, FrameSelection Selection);

public static partial class FrameArchive
{
    sealed class Hit
    {
        int left=int.MaxValue, top=int.MaxValue, right, bottom;
        int closest=int.MaxValue, x, y;
        public int Count { get; private set; }
        public FramePoint Point => new(x,y,Count);
        public FrameBox Visible => new(left,top,right-left+1,bottom-top+1);

        public void Add(int px,int py,int distance)
        {
            Count++;
            left=Math.Min(left,px);
            top=Math.Min(top,py);
            right=Math.Max(right,px);
            bottom=Math.Max(bottom,py);
            if (distance>=closest) return; // tie break in raster order
            closest=distance;
            x=px;
            y=py;
        }
    }

    sealed class Selection
    {
        readonly FrameBox box;
        readonly FrameControl[] controls;
        readonly int[] owner;
        readonly int cx,cy;
        readonly Dictionary<uint,Hit> objects=[];
        readonly Dictionary<int,Hit> ui=[];
        int objectPixels,uiPixels,unassigned;

        public Selection(int width,int height,FrameBox bounds,FrameControl[] controls,int limit)
        {
            if (width is <1 or >4096 || height is <1 or >4096 ||
                bounds.X<0 || bounds.Y<0 || bounds.Width<1 || bounds.Height<1 ||
                bounds.Width>width-bounds.X || bounds.Height>height-bounds.Y)
                throw new ArgumentOutOfRangeException(nameof(bounds),"Selection must be inside the frame");
            if (limit is <1 or >256) throw new ArgumentOutOfRangeException(nameof(limit));
            box=bounds;
            this.controls=controls;
            owner=new int[box.Width];
            cx=2*box.X+box.Width-1;
            cy=2*box.Y+box.Height-1;
        }

        public void Row(int y)
        {
            // Paint back to front. The first declared control wins even with duplicate labels.
            Array.Fill(owner,-1);
            for (int i=controls.Length-1;i>=0;i--)
            {
                var b=controls[i];
                if (y<b.Y || (long)y-b.Y>=b.Height) continue;
                int left=Math.Max(b.X,box.X);
                long right=Math.Min((long)b.X+b.Width,box.X+box.Width);
                if (right>left) owner.AsSpan(left-box.X,(int)right-left).Fill(i);
            }
        }

        static Hit Bucket<T>(Dictionary<T,Hit> table,T id) where T:notnull
        {
            if (!table.TryGetValue(id,out var hit)) table.Add(id,hit=new());
            return hit;
        }

        public void Pixel(int x,int y,uint id,bool covered=false,bool? mask=null)
        {
            int index=owner[x-box.X];
            Hit hit;
            if (mask ?? (index>=0))
            {
                uiPixels++;
                hit=Bucket(ui,index);
            }
            else if (id!=0)
            {
                objectPixels++;
                hit=Bucket(objects,id);
            }
            else
            {
                if (covered) unassigned++;
                return;
            }
            int dx=2*x-cx,dy=2*y-cy;
            hit.Add(x,y,dx*dx+dy*dy);
        }

        public FrameSelection Finish(int limit,JsonElement observations=default)
        {
            ObjectHit Describe(KeyValuePair<uint,Hit> item)
            {
                var (id,hit)=item;
                JsonElement obs=default;
                if (observations.ValueKind==JsonValueKind.Object)
                    observations.TryGetProperty(id.ToString(System.Globalization.CultureInfo.InvariantCulture),out obs);
                string? Field(string key) => obs.ValueKind==JsonValueKind.Object &&
                    obs.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String ? v.GetString() : null;
                return new(id,Field("entity"),Field("kind"),Field("state"),hit.Point,hit.Visible);
            }
            var visible=objects.OrderByDescending(p=>p.Value.Count).ThenBy(p=>p.Key).Take(limit).Select(Describe);
            var buttons=ui.OrderByDescending(p=>p.Value.Count).ThenBy(p=>p.Key).Take(limit)
                .Select(p=>new ControlHit(p.Key,p.Key<0?"hud":controls[p.Key].Name,p.Value.Point,p.Value.Visible));
            return new(box,objectPixels,uiPixels,box.Width*box.Height-objectPixels-uiPixels-unassigned,
                unassigned,objects.Count,ui.Count,visible.ToArray(),buttons.ToArray());
        }
    }

    /// <summary>Scan a live, top-down ID buffer behind rectangular controls, without GPU readback.</summary>
    public static FrameSelection Select(int width,int height,FrameControl viewport,ReadOnlySpan<uint> ids,
        FrameControl[] controls,FrameBox bounds,int limit=32)
    {
        var selection=new Selection(width,height,bounds,controls,limit);
        if (viewport.Width<1 || viewport.Height<1 || viewport.X<0 || viewport.Y<0 ||
            viewport.Width>width-viewport.X || viewport.Height>height-viewport.Y ||
            ids.Length!=viewport.Width*viewport.Height)
            throw new ArgumentException("Expected the complete viewport ID plane");
        for (int y=bounds.Y;y<bounds.Y+bounds.Height;y++)
        {
            selection.Row(y);
            for (int x=bounds.X;x<bounds.X+bounds.Width;x++)
                selection.Pixel(x,y,viewport.Contains(x,y)?ids[(y-viewport.Y)*viewport.Width+x-viewport.X]:0);
        }
        return selection.Finish(limit);
    }

    public static FrameRegion InspectRegion(string project,string session,string frame,FrameBox bounds,
        string? branch=null,int limit=32) =>
        InspectRegionSession(SessionRoot(project,session),frame,bounds,branch,limit);

    /// <summary>Read only intersecting rows of layered frames. Legacy maps contain IDs then depth.</summary>
    public static FrameRegion InspectRegionSession(string root,string frame,FrameBox bounds,
        string? branch=null,int limit=32)
    {
        var (path,doc,meta,w,h,vp,layered,hasHud)=OpenFrame(root,frame,branch);
        FrameControl[] controls=meta.TryGetProperty("ui",out var ui)?ui.Deserialize<FrameControl[]>(Wire.Json)??[]:[];
        var selection=new Selection(w,h,bounds,controls,limit);
        int start=Math.Max(vp.X,bounds.X),end=Math.Min(vp.X+vp.Width,bounds.X+bounds.Width);
        using var zip=layered?ZipFile.OpenRead(Path.Combine(path,"layers.zip")):null;
        using var map=layered?null:new BrotliStream(File.OpenRead(Path.Combine(path,"maps.br")),CompressionMode.Decompress);
        uint[] ids=layered?[]:new uint[vp.Width];
        Sample[] strip=layered?new Sample[vp.Width*Rows]:[];
        byte[] mask=hasHud?new byte[strip.Length]:[];
        int loaded=-1;
        for (int y=bounds.Y;y<bounds.Y+bounds.Height;y++)
        {
            selection.Row(y);
            int v=y-vp.Y;
            if (start<end && v>=0 && v<vp.Height)
            {
                if (map!=null)
                {
                    while (loaded<v)
                    {
                        map.ReadExactly(MemoryMarshal.AsBytes(ids.AsSpan()));
                        loaded++;
                    }
                }
                else if (loaded!=v/Rows)
                {
                    loaded=v/Rows;
                    int count=vp.Width*Math.Min(Rows,vp.Height-loaded*Rows);
                    ReadStrip(zip!,loaded,"bin",MemoryMarshal.AsBytes(strip.AsSpan(0,count)));
                    if (hasHud) ReadStrip(zip!,loaded,"hud",mask.AsSpan(0,count));
                }
            }
            for (int x=bounds.X;x<bounds.X+bounds.Width;x++)
            {
                if (!vp.Contains(x,y)) selection.Pixel(x,y,0,mask:hasHud?false:null);
                else if (!layered) selection.Pixel(x,y,ids[x-vp.X]);
                else
                {
                    int i=(v%Rows)*vp.Width+x-vp.X;
                    ref readonly var sample=ref strip[i];
                    bool covered=sample.N.Covered;
                    selection.Pixel(x,y,covered?sample.Id:0,covered,hasHud?!covered && mask[i]!=0:null);
                }
            }
        }
        return new(frame,meta.GetProperty("session").GetString()!,meta.GetProperty("branch").GetString()!,
            meta.GetProperty("tick").GetInt64(),selection.Finish(limit,doc.GetProperty("objects")));
    }
}
