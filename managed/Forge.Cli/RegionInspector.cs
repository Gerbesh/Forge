#if !PLAYER
using System.Drawing.Drawing2D;
using System.Text.Json;

namespace Forge;

internal sealed partial class Player
{
    // Never dispatch clicks to gameplay while the user is measuring a region.
    bool measuring;
    Point? regionStart;
    FrameBox? regionBox;
    FrameSelection? regionHits;
    int hitIndex;
    string hitName="";
    int HitCount => regionHits is { } s ? s.Objects.Length+s.Controls.Length : 0;
    ObjectHit? HitObject => regionHits is { } s && hitIndex<s.Objects.Length ? s.Objects[hitIndex] : null;
    ControlHit? HitControl => regionHits is { } s && hitIndex>=s.Objects.Length && hitIndex<HitCount
        ? s.Controls[hitIndex-s.Objects.Length] : null;
    FramePoint? HitPoint => HitObject?.Point ?? HitControl?.Point;

    void ExitRegion()
    {
        if (!measuring) return;
        measuring=false;
        regionStart=null;
        regionBox=null;
        regionHits=null;
        Capture=false;
        Cursor=Cursors.Default;
        Invalidate();
    }

    bool RegionKey(KeyEventArgs e)
    {
        if (host==null || !measuring && e.KeyCode!=Keys.F6) return false;
        e.SuppressKeyPress=true;
        if (!measuring)
        {
            paused=true;
            dragging=false;
            Capture=false;
            contact.Cancel();
            controllers.Reset();
            measuring=true;
            Cursor=Cursors.Cross;
            Invalidate();
        }
        else if (e.KeyCode is Keys.Escape or Keys.F6) ExitRegion();
        else if (e.KeyCode==Keys.Enter && HitObject is { } hit)
        {
            // Use the inspector, not ClickAt. A click could place cargo or trigger a game action.
            selected=hit.Id;
            ExitRegion();
            Changed();
        }
        else if (HitCount>0 && e.KeyCode is Keys.Tab or Keys.Up or Keys.Down)
        {
            bool previous=e.KeyCode==Keys.Up || e.KeyCode==Keys.Tab && e.Shift;
            ShowHit((hitIndex+HitCount+(previous?-1:1))%HitCount);
        }
        return true;
    }

    void ShowHit(int index)
    {
        hitIndex=index;
        hitName="";
        if (HitObject is { } actor)
        {
            hitName="#"+actor.Id;
            try
            {
                var obs=JsonSerializer.SerializeToElement(World.Inspect(actor.Id),Wire.Json);
                if (obs.ValueKind==JsonValueKind.Object &&
                    (obs.TryGetProperty("entity",out var name) && name.ValueKind==JsonValueKind.String ||
                     obs.TryGetProperty("kind",out name)))
                    hitName+="  "+name;
            }
            catch (ArgumentException) { } // Geometry with no observation still has a useful ID.
        }
        else if (HitControl is { } control) hitName="UI  "+control.Name;
        Invalidate();
    }

    Point RegionPoint(Point p) => new(Math.Clamp(p.X,0,ClientSize.Width-1),Math.Clamp(p.Y,0,ClientSize.Height-1));

    void BeginRegion(Point p)
    {
        regionHits=null;
        regionStart=RegionPoint(p);
        Capture=true;
        MoveRegion(p);
    }

    void MoveRegion(Point p)
    {
        if (regionStart is not Point a) return;
        var b=RegionPoint(p);
        regionBox=new(Math.Min(a.X,b.X),Math.Min(a.Y,b.Y),Math.Abs(a.X-b.X)+1,Math.Abs(a.Y-b.Y)+1);
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture && (regionStart!=null || sketch is { Dragging:true })) CloseTools();
        base.OnMouseCaptureChanged(e);
    }

    void EndRegion(Point p)
    {
        if (regionStart==null) return;
        MoveRegion(p);
        regionStart=null;
        Capture=false;
        if (refresh) Refresh();
        if (regionBox is not { } box) return;
        if (ClientSize.Width>4096 || ClientSize.Height>4096)
        {
            ExitRegion();
            Notice(Design.Locale=="ru"?"Для выбора уменьшите окно до 4096 × 4096":"Resize the window to 4096 × 4096 or smaller");
            return;
        }
        regionHits=FrameArchive.Select(ClientSize.Width,ClientSize.Height,
            new("scene",viewport.Left,viewport.Top,viewport.Width,viewport.Height),view.Ids,
            elements.Select(b=>new FrameControl(b.Name,b.X,b.Y,b.Width,b.Height)).ToArray(),box);
        ShowHit(0);
    }

    // Only the explicit live UI capture includes an annotated preview. The main PNG,
    // pixel planes and hit controls always describe the unobscured, paused board.
    FrameOverlay RegionCapture(Bitmap bmp,Graphics g)
    {
        var active=regionHits;
        return new(bmp.Width,bmp.Height,path=>
        {
            bmp.Save(path,System.Drawing.Imaging.ImageFormat.Png);
            if (active==null) return;
            DrawRegion(g);
            bmp.Save(Path.Combine(Path.GetDirectoryName(path)!,"selection.png"),System.Drawing.Imaging.ImageFormat.Png);
        },active==null?null:new { active.Bounds, point=HitPoint, id=HitObject?.Id, control=HitControl?.Index,
            active.TotalObjects,active.TotalControls,active.ObjectPixels,active.UiPixels });
    }

    void DrawRegion(Graphics g)
    {
        if (!measuring) return;
        bool ru=Design.Locale=="ru";
        var saved=g.Save();
        g.ResetTransform();
        float s=Math.Max(.9f,scale);
        using var accent=new SolidBrush(Rgb(0x89F0CC));
        using var ink=new SolidBrush(Rgb(Ink));
        using var bg=new SolidBrush(Rgb(Deep));
        using var dim=new SolidBrush(Color.FromArgb(78,2,14,24));
        using var line=new Pen(accent,Math.Max(1,s));
        using var outline=new Pen(bg,Math.Max(3,3*s));
        string title=ru?"Выбор области":"Inspect region";
        string help=ru?"Обведите мышью объект или элемент интерфейса     ·     Esc  выйти"
            :"Drag over an object or a control     ·     Esc  close";
        if (regionBox is { } b)
        {
            var r=new Rectangle(b.X,b.Y,b.Width,b.Height);
            g.SetClip(r,CombineMode.Exclude);
            g.FillRectangle(dim,ClientRectangle);
            g.ResetClip();
            g.DrawRectangle(outline,r.X,r.Y,r.Width-1,r.Height-1);
            g.DrawRectangle(line,r.X,r.Y,r.Width-1,r.Height-1);
            title=$"X {b.X}   Y {b.Y}     ·     {b.Width} × {b.Height}";
            if (regionHits is { } hits)
            {
                title+=ru?$"     ·     Объектов {hits.TotalObjects}     ·     Элементов UI {hits.TotalControls}"
                    :$"     ·     Objects {hits.TotalObjects}     ·     Controls {hits.TotalControls}";
                if (HitPoint is { } p)
                {
                    float d=7*s;
                    g.SmoothingMode=SmoothingMode.AntiAlias;
                    g.DrawEllipse(outline,p.X-d,p.Y-d,2*d,2*d);
                    g.DrawEllipse(line,p.X-d,p.Y-d,2*d,2*d);
                    g.FillEllipse(accent,p.X-s,p.Y-s,2*s,2*s);
                    help=$"{hitIndex+1}/{HitCount}    {hitName}   ·   {p.Count} px    ·    Tab   ↕    ";
                    if (HitObject!=null) help+=ru?"Enter  выбрать    ":"Enter  inspect    ";
                    help+=ru?"Esc  выйти":"Esc  close";
                }
            }
        }
        int width=Math.Min(ClientSize.Width-16,(int)(669*s)),height=(int)(64*s);
        int y=regionBox is { } area && area.Y+area.Height/2>ClientSize.Height/2 ? 4 : ClientSize.Height-height-(int)(21*s);
        var panel=new Rectangle((ClientSize.Width-width)/2,y,width,height);
        using var bold=new Font("Segoe UI",15*s,FontStyle.Bold,GraphicsUnit.Pixel);
        using var normal=new Font("Segoe UI",14*s,FontStyle.Regular,GraphicsUnit.Pixel);
        using var sf=new StringFormat { Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center,
            FormatFlags=StringFormatFlags.NoWrap,Trimming=StringTrimming.EllipsisCharacter };
        g.FillRectangle(bg,panel);
        g.DrawRectangle(line,panel);
        g.DrawString(title,bold,accent,new RectangleF(panel.X+6,y+3*s,width-12,29*s),sf);
        g.DrawString(help,normal,ink,new RectangleF(panel.X+6,y+30*s,width-12,28*s),sf);
        g.Restore(saved);
    }
}
#endif
