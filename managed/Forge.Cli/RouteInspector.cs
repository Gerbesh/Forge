#if !PLAYER
using System.Drawing.Drawing2D;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Forge;

internal sealed partial class Player
{
    sealed class RouteSketch(IGridRouteEditor editor)
    {
        public readonly IGridRouteEditor Editor=editor;
        public List<Cell> Points=[];
        public RoutePreview? Preview;
        public Cell? LastSample, Rejected;
        public bool Dragging, Reset;
        public int StrokeStart;
        public string? File;
        public string Error="";
        public bool Ready => Preview!=null && Error=="" && (Reset || Points.Count>0);
        public Input Command => GridRoute.Create(Editor.RouteAction,Points);
    }

    RouteSketch? sketch;
    bool Russian => Design.Locale=="ru";

    void CloseTools()
    {
        CloseSource();
        if (sketch!=null)
        {
            sketch=null;
            Capture=false;
            Cursor=Cursors.Default;
            Invalidate();
        }
        ExitRegion();
    }

    bool RouteKey(KeyEventArgs e)
    {
        if (sketch is not { } draft)
        {
            if (e.KeyCode!=Keys.F7 || host==null || World is not IGridRouteEditor editor) return false;
            e.SuppressKeyPress=true;
            ExitRegion();
            paused=true;
            dragging=false;
            Capture=false;
            contact.Cancel();
            controllers.Reset();
            if (refresh) Refresh();
            sketch=new(editor);
            Cursor=Cursors.Cross;
            Invalidate();
            return true;
        }

        e.SuppressKeyPress=true;
        if (e.KeyCode is Keys.Escape or Keys.F7) CloseTools();
        else if (!draft.Dragging)
        {
            switch (e.KeyCode)
            {
                case Keys.Back: UndoPoint(draft); break;
                case Keys.Delete:
                    draft.Points.Clear();
                    draft.Reset=true;
                    UpdateSketch(draft,[]);
                    break;
                case Keys.L:
                    LoadSketch(draft);
                    break;
                case Keys.S when draft.Ready:
                    SaveSketch(draft);
                    break;
                case Keys.Enter when draft.Ready:
                    // Act also forks when the user has scrubbed into history.
                    var command=draft.Command;
                    CloseTools();
                    Act(command);
                    showRoute=true;
                    break;
            }
        }
        return true;
    }

    void SaveSketch(RouteSketch draft)
    {
        // Only a deliberate save adds editable input to the project. Exclude
        // runtime folders so the active recording keeps the same contract.
        var text=draft.Command.Data!.Value.GetRawText();
        var bytes=Encoding.UTF8.GetBytes(text+"\n");
        string relative="authoring/routes/"+Wire.Digest(bytes)[..16].ToLowerInvariant()+".json";
        string path=Path.Combine(project.Root,relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(bytes);
        }
        else if (!File.ReadAllBytes(path).SequenceEqual(bytes))
            throw new IOException(Russian?"Файл изменён вручную. Выберите другой маршрут.":"The saved file has changed. Choose a different path.");
        draft.File=relative;
        Invalidate();
    }

    void LoadSketch(RouteSketch draft)
    {
        var folder=Path.Combine(project.Root,"authoring","routes");
        var files=Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder,"*.json").Order(StringComparer.Ordinal).ToArray()
            : [];
        if (files.Length==0)
        {
            Notice(Russian?"В проекте ещё нет сохранённых маршрутов.":"There are no saved routes in this project.");
            return;
        }
        int index=Array.FindIndex(files,path=>Path.GetFileName(path)==Path.GetFileName(draft.File));
        var file=files[(index+1)%files.Length];
        // Move the cursor even on a bad file so the next L can still load a valid sketch.
        draft.File="authoring/routes/"+Path.GetFileName(file);
        try
        {
            using var input=File.OpenRead(file);
            if (input.Length>16384) throw new InvalidDataException("Route file is too large");
            using var document=JsonDocument.Parse(input);
            var points=GridRoute.Read(document.RootElement);
            var preview=draft.Editor.PreviewRoute(points);
            draft.Preview=preview;
            draft.Points=[..points];
            draft.Reset=points.Length==0;
            draft.Rejected=null;
            draft.Error="";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            draft.Error=(Russian?"Не удалось открыть   ":"Could not open   ")+draft.File;
        }
        Invalidate();
    }

    Cell? GroundCell(Point p)
    {
        // Cast through the centre of the output pixel, not the top face of a
        // tilted rack or a character. This is the matrix of the current view.
        if (!viewport.Contains(p) || elements.Any(b=>new Rectangle(b.X,b.Y,b.Width,b.Height).Contains(p)) ||
            !Matrix4x4.Invert(view.Matrix,out var inverse)) return null;
        float x=2*(p.X-viewport.Left+.5f)/viewport.Width-1;
        float y=1-2*(p.Y-viewport.Top+.5f)/viewport.Height;
        Vector3 PointAt(float z)
        {
            var a=Vector4.Transform(new Vector4(x,y,z,1),inverse);
            return new(a.X/a.W,a.Y/a.W,a.Z/a.W);
        }
        var a=PointAt(0);
        var ray=PointAt(1)-a;
        if (Math.Abs(ray.Y)<1e-6f) return null;
        float t=-a.Y/ray.Y;
        if (!(t>=0 && t<=1)) return null;
        var hit=a+t*ray;
        return new((int)MathF.Floor(hit.X+.5f),(int)MathF.Floor(hit.Z+.5f));
    }

    void StartStroke(MouseEventArgs e)
    {
        var draft=sketch!;
        if (draft.Dragging) return;
        if (e.Button==MouseButtons.Right) { UndoPoint(draft); return; }
        if (e.Button!=MouseButtons.Left || GroundCell(e.Location)==null) return;
        draft.StrokeStart=draft.Points.Count;
        draft.LastSample=null;
        draft.Dragging=true;
        Capture=true;
        ExtendStroke(e.Location);
    }

    void ExtendStroke(Point p)
    {
        var draft=sketch!;
        if (GroundCell(p) is not { } cell || cell==draft.LastSample) return;
        draft.LastSample=cell;
        var points=new List<Cell>(draft.Points);
        // Keep intentional clicks, compress straight runs within one drag.
        if (points.Count>draft.StrokeStart && points.Count>=2)
        {
            var a=points[^2];
            var b=points[^1];
            if (a.X==b.X && b.X==cell.X && Math.Sign(b.Z-a.Z)==Math.Sign(cell.Z-b.Z) ||
                a.Z==b.Z && b.Z==cell.Z && Math.Sign(b.X-a.X)==Math.Sign(cell.X-b.X))
                points.RemoveAt(points.Count-1);
        }
        if (points.Count==0 || points[^1]!=cell) points.Add(cell);
        UpdateSketch(draft,points);
    }

    void UndoPoint(RouteSketch draft)
    {
        if (draft.Error=="" && draft.Points.Count>0) draft.Points.RemoveAt(draft.Points.Count-1);
        draft.Reset=false;
        UpdateSketch(draft,draft.Points);
    }

    void UpdateSketch(RouteSketch draft,List<Cell> points)
    {
        draft.File=null;
        draft.Rejected=null;
        draft.Error="";
        try
        {
            if (points.Count>GridRoute.Limit)
            {
                draft.Error=Russian?"Достигнут предел в 64 точки":"Limit of 64 points reached";
                draft.Rejected=points[^1];
            }
            else
            {
                var preview=points.Count>0 || draft.Reset ? draft.Editor.PreviewRoute(points) : null;
                draft.Points=points;
                draft.Preview=preview;
                if (points.Count!=0) draft.Reset=false;
            }
        }
        catch (ArgumentException) when (points.Count>0)
        {
            draft.Rejected=points[^1];
            draft.Error=Russian?"Недопустимая точка. Выберите клетку пола до стойки.":"Invalid waypoint. Choose a floor tile before the counter.";
        }
        Invalidate();
    }

    FrameOverlay SketchCapture(Bitmap bitmap,Graphics canvas)
    {
        var draft=sketch!;
        return new(bitmap.Width,bitmap.Height,path=>
        {
            bitmap.Save(path,System.Drawing.Imaging.ImageFormat.Png);
            DrawSketch(canvas);
            bitmap.Save(Path.Combine(Path.GetDirectoryName(path)!,"route.png"),System.Drawing.Imaging.ImageFormat.Png);
        },Sketch:new {
            action=draft.Editor.RouteAction,via=draft.Command.Data,draft.Ready,draft.Reset,draft.Rejected,
            draft.Preview,draft.File,command=draft.Ready?$"command {draft.Editor.RouteAction} --via '{draft.Command.Data}'":null
        });
    }

    void DrawSketch(Graphics g)
    {
        if (sketch is not { } draft) return;
        var saved=g.Save();
        g.ResetTransform();
        g.SmoothingMode=SmoothingMode.AntiAlias;
        g.SetClip(viewport);
        float s=Math.Max(.9f,scale);
        using var main=new SolidBrush(Rgb(0x86F8CA));
        using var warn=new SolidBrush(Rgb(Sun));
        using var white=new SolidBrush(Rgb(Ink));
        using var dark=new SolidBrush(Rgb(Deep));
        using var line=new Pen(main,3*s) {LineJoin=LineJoin.Round};
        using var edge=new Pen(dark,6*s) {LineJoin=LineJoin.Round};
        using var warning=new Pen(warn,3*s);
        using var bold=new Font("Segoe UI",15*s,FontStyle.Bold,GraphicsUnit.Pixel);
        using var small=new Font("Segoe UI",12*s,FontStyle.Bold,GraphicsUnit.Pixel);
        using var normal=new Font("Segoe UI",14*s,FontStyle.Regular,GraphicsUnit.Pixel);
        using var sf=new StringFormat { Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center,
            FormatFlags=StringFormatFlags.NoWrap,Trimming=StringTrimming.EllipsisCharacter };

        PointF ProjectCell(float x,float z)
        {
            var p=Vector3.Transform(new Vector3(x,.06f,z),view.Matrix);
            return new(viewport.Left+(p.X+1)*viewport.Width*.5f,viewport.Top+(1-p.Y)*viewport.Height*.5f);
        }
        void Cross(Cell c)
        {
            var p=ProjectCell(c.X,c.Z);
            float r=s*12;
            g.DrawLine(warning,p.X-r,p.Y-r,p.X+r,p.Y+r);
            g.DrawLine(warning,p.X-r,p.Y+r,p.X+r,p.Y-r);
        }
        if (draft.Preview is { } preview)
        {
            var start=ProjectCell(preview.Start.X,preview.Start.Z);
            PointF[] route=[start,..preview.Path.Select(c=>ProjectCell(c.X,c.Z))];
            if (route.Length>1)
            {
                g.DrawLines(edge,route);
                g.DrawLines(line,route);
            }
            if (preview.BeyondObstacle.Length!=0)
            {
                PointF[] rest=[route[^1],..preview.BeyondObstacle.Select(c=>ProjectCell(c.X,c.Z))];
                using var dashed=new Pen(warn,2.7f*s) {DashStyle=DashStyle.Dash,LineJoin=LineJoin.Round};
                using var border=new Pen(dark,4.8f*s) {DashPattern=[1.7f,.56f],LineJoin=LineJoin.Round};
                g.DrawLines(border,rest);
                g.DrawLines(dashed,rest);
            }
            if (preview.BlockedBy is Cell obstacle) Cross(obstacle);
        }
        var seen=new HashSet<Cell>();
        for (int i=0;i<draft.Points.Count;i++)
        {
            var cell=draft.Points[i];
            if (!seen.Add(cell)) continue;
            var p=ProjectCell(cell.X,cell.Z);
            var area=new RectangleF(p.X-11*s,p.Y-11*s,22*s,22*s);
            g.FillEllipse(dark,area);
            g.DrawEllipse(line,area);
            g.DrawString((i+1).ToString(),small,white,area,sf);
        }
        if (draft.Rejected is Cell rejected) Cross(rejected);
        g.ResetClip();
        var banner=new RectangleF(ox+19*scale,oy+720*scale,1403*scale,73*scale);
        g.FillRectangle(dark,banner);
        g.DrawRectangle(line,banner);
        string title=Russian?"Нарисуйте путь по полу или расставьте точки щелчками":"Drag on the floor or click to place waypoints";
        bool problem=draft.Error!="" || draft.Preview?.BlockedBy!=null;
        if (draft.Error!="") title=draft.Error;
        else if (draft.File!=null) title=draft.File;
        else if (draft.Reset) title=Russian?"Вернуть автоматический маршрут":"Restore automatic routing";
        else if (draft.Preview is { } plan)
        {
            title=Russian?$"Точек  {draft.Points.Count}    ·    Клеток пути  {plan.Path.Length}"
                :$"Waypoints  {draft.Points.Count}    ·    Path length  {plan.Path.Length} cells";
            if (plan.BlockedBy is Cell blocked)
            {
                title+=(Russian?"    ·    Препятствие  ":"    ·    Blocked at  ")+$"({blocked.X}, {blocked.Z})";
                title+=Russian?"    ·    Пунктиром показан путь после освобождения прохода":"    ·    Dashed path assumes the obstacle is removed";
            }
        }
        if (seek!=null) title+=Russian?"    ·    В новой ветке":"    ·    In a new branch";
        string help=Russian?"Enter  применить     ·     ПКМ  убрать точку     ·     Del  сбросить     ·     S  сохранить     ·     L  открыть по кругу     ·     Esc  выйти"
            :"Enter  apply     ·     Right-click  undo point     ·     Del  reset     ·     S  save     ·     L  cycle files     ·     Esc  close";
        float half=banner.Height/2;
        g.DrawString(title,bold,problem?warn:main,new RectangleF(banner.X,banner.Y,banner.Width,half),sf);
        g.DrawString(help,normal,white,new RectangleF(banner.X,banner.Y+half,banner.Width,half),sf);
        g.Restore(saved);
    }
}
#endif
