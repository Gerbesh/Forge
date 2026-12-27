using System.Diagnostics;
using Forge.UI;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text.Json;
namespace Forge;

internal sealed partial class Player : Form
{
    readonly Session session;
#if PLAYER
    readonly Forge.Telemetry.Collector? Metrics;
    void DiscardMetrics()
    {
        if (Metrics?.Active != true) return;
        Metrics.Discard();
        Notice(Design.Locale == "ru" ? "Сбор отключён. Счётчики очищены." : "Collection off. Counters cleared.");
    }
#endif
    readonly Host? host;
    Project project;
    readonly GameAudio audio = new();
    StudioDesign Design => project.Design;
    string T(string key) => Design.Text(key);
    bool showRoute, showComparison, showPose;
    string? focused;
    readonly View view = new();
    readonly System.Windows.Forms.Timer clock = new() { Interval = 12 };
    readonly Stopwatch watch = Stopwatch.StartNew();
    readonly List<(RectangleF Rect, Action Press)> hits = [];
    float angle, zoom = 1, scale = 1;
    int speed = 1;
    long? seek;
    IGame? historical;
    IGame World => historical ?? session.Game;
    uint selected;
    bool paused = true, refresh = true, dragging;
    Point lastMouse;
    Rectangle viewport;
    RectangleF scrub;
    float ox, oy;
    double elapsed;
    string note = "";
    long clearNote;
    int serial;
#if !PLAYER
    IDisposable? channel;
#endif
    internal Player(Session s, Host? dev, Project version, bool compare = false, bool route = false,
                    bool pose = false, Forge.Telemetry.Collector? metrics = null)
    {
#if PLAYER
        Metrics = metrics;
#endif
        showPose=dev!=null && pose;
        showComparison = dev != null && compare;
        showRoute = dev != null && route;
        project = version; view.Design = version.Design;
        session = s; host = dev; selected = World.Info.Actor;
        audio.Observe(World, s.Branch, false);
        Text = World.Info.Name + "  /  Forge"; StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true; DoubleBuffered = true; AutoScaleMode = AutoScaleMode.None;
        BackColor = Rgb(0x142531); ClientSize = new(1600, 900);
        MinimumSize = new(960, 580);
        var qa = Environment.GetEnvironmentVariable("FORGE_QA_RESOLUTION");
        if (qa is "1920x1080" or "2560x1440")
        {
            FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual;
            Location = Point.Empty; ClientSize = qa == "1920x1080" ? new(1920, 1080) : new(2560, 1440);
        }
        else WindowState = FormWindowState.Maximized;
        clock.Tick += (_, _) => Guard(TickFrame);
    }
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
#if PLAYER
        if (Metrics?.Active == true)
            Notice(Design.Locale == "ru" ? "Статистика хранится локально. F9 отключит сбор и очистит счётчики."
                : "Local statistics enabled. Press F9 to stop and clear counters.");
#endif
#if !PLAYER
        if (host != null) channel = new Bridge(host.Root, session.Name, this, a =>
        {
            if (a.Op is "reload" or "command" or "simulate" or "fork" or "switch") CloseTools();
            if (a.Op == "reload")
            {
                if (a.Has("branch")) throw new ArgumentException("Reload applies to the whole session");
                return UpdateProject(Preferences.From(a), a.Has("undo"), true);
            }
            if (a.Op == "capture" && a.Get("branch") is null && !a.Has("camera") && !a.Has("width") && !a.Has("height"))
            {
                if (a.Has("ui")) return CaptureBoard(host, ClientSize.Width, ClientSize.Height, a.Layers);
                var current = new View() { Design = Design.ForCapture(a) };
                current.Render(World, 1920, 1080, selected, angle, zoom, layers: a.Layers);
                return Frames.Store(session, host.State, World, current, angle, zoom, selected, null, new(0, 0, 1920, 1080), []);
            }
            if (a.Op=="context" && a.Has("code") && !a.Has("branch"))
                return host.Source(World,a[1]).Excerpt(a.Int("code",1));
            var r = host.Execute(a); if (a.Op is "command" or "simulate" or "fork" or "switch") { ToLive(); paused = true; Changed(); }
            return r;
        });
#endif
        watch.Restart(); clock.Start(); Focus();
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            clock.Dispose();
            orderPanel.Dispose();
#if PLAYER
            ReleaseGraphics();
#endif
            audio.Dispose();
#if !PLAYER
            channel?.Dispose();
#endif
        }
        base.Dispose(disposing);
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        clock.Stop(); host?.Save(); base.OnFormClosing(e);
    }
    protected override void OnResize(EventArgs e) { base.OnResize(e); Changed(); }
    void Changed()
    {
#if !PLAYER
        CloseTools();
#endif
        refresh = true;
        Invalidate();
    }
    void Notice(string msg)
    {
        note = msg; clearNote = Environment.TickCount64 + 3500; Invalidate();
    }
    void Guard(Action fn)
    {
        try { fn(); }
        catch (Exception ex) { paused = true; Notice(ex.Message); }
    }
    void TickFrame()
    {
        double seconds = watch.Elapsed.TotalSeconds; watch.Restart();
        if (note != "" && Environment.TickCount64 > clearNote) { note = ""; Invalidate(); }
#if !PLAYER
        if (measuring || sketch != null || sourcePane != null) return;
#else
        BeginGraphicsInput(seconds);
#endif
        ReadControllers();
#if PLAYER
        if (output!=null && (output.PollGraphics(SceneRect) || output.ReconstructionReady))
            Invalidate();
        if (paused) UpdateSamples();
#endif
        if (paused) return;
        elapsed += Math.Min(.25, seconds) * speed * session.Hz;
        int n = (int)elapsed;
        elapsed -= n;
#if PLAYER
        UpdateSamples();
#endif
        if (n == 0) return;
        if (seek is long tick)
        {
            if (tick + n >= session.Game.Tick) { ToLive(); paused = true; }
            else Seek(tick + n, false);
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
#if PLAYER
                Diagnostics.StepPlayer(project, session, Metrics);
#else
                session.Advance(1);
#endif
                if (!World.Active && session.Head().GetProperty("pending").GetInt32() == 0) { paused = true; host?.Save(); break; }
            }
            audio.Observe(World, session.Branch, true);
        }
        Changed();
    }
    void ToLive() { seek = null; historical = null; elapsed = 0; audio.Observe(World, session.Branch, false); }
    void Seek(long tick, bool stop = true)
    {
        if (stop) paused = true;
        tick = Math.Clamp(tick, 0, session.Game.Tick);
        if (tick == session.Game.Tick) ToLive();
        else { historical = session.Read(session.Branch, tick); seek = tick; audio.Observe(World, session.Branch, false); }
        Changed();
    }
    string Unique(bool branch)
    {
        string id;
        var list = session.List().EnumerateArray().ToArray();
        do
        {
            serial++;
            id = branch && serial < 26 ? ((char)('A' + serial)).ToString() : (branch ? "v" : "p") + serial;
        } while (list.Any(b => b.GetProperty("branch").GetString() == id ||
             b.GetProperty("points").EnumerateArray().Any(p => p.GetProperty("name").GetString() == id)));
        return id;
    }
    void Fork()
    {
        session.Fork(Unique(true), seek); ToLive(); paused = true; host?.Save();
        Notice(T("newBranch") + " " + session.Branch); Changed();
    }
    void Switch(string name) { session.Switch(name); ToLive(); paused = true; host?.Save(); Changed(); }
    void Snapshot()
    {
        if (seek.HasValue) Fork();
        var name = Unique(false); session.Snapshot(name); host?.Save(); Notice(T("snapshot") + " " + name); Invalidate();
    }
    void Act(Input command)
    {
        if (seek.HasValue) Fork();
#if PLAYER
        try { session.Submit(command); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            Metrics?.Command(false);
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.CaptureFailure(ex, "command", project, session, command);
            throw;
        }
        Metrics?.Command(true);
#else
        session.Submit(command);
#endif
        focused = null; contact.Cancel(); selected = World.Info.Actor; paused = !World.Active;
        audio.Observe(World, session.Branch, true);
        watch.Restart(); elapsed = 0; host?.Save(); note = ""; Changed();
    }
    void Toggle() { paused = !paused; watch.Restart(); Invalidate(); }
    void Camera() { angle = 0; zoom = 1; Changed(); }
    void Restart()
    {
        session.Fork(Unique(true), point: "origin"); ToLive(); paused = true; selected = World.Info.Actor; host?.Save(); Changed();
#if PLAYER
        Metrics?.Restart();
#endif
    }
    void Wheel(int dir) { zoom = Math.Clamp(zoom + dir * .1f, .65f, 2.4f); Changed(); }
    PointF Local(Point pos) => new((pos.X - ox) / scale, (pos.Y - oy) / scale);
    void ClickAt(Point point)
    {
#if PLAYER
        if (GraphicsOpen)
        {
            if (graphicsHeader.Contains(Local(point))) ToggleGraphics();
            else GraphicsAction(output!.Menu!.Layout?.Hit(point.X-graphicsPanel.X,point.Y-graphicsPanel.Y));
            return;
        }
#endif
        if (OrderActionAt(point) is string action)
        {
            if (World.CanApply(action)) Act(new(action));
            return;
        }
        var p = Local(point);
        foreach (var hit in hits) if (hit.Rect.Contains(p)) { hit.Press(); return; }
        if (host != null && scrub.Contains(p))
        {
            Seek((long)Math.Round((p.X - scrub.Left) / scrub.Width * session.Game.Tick)); return;
        }
        if (elements.Any(b => new Rectangle(b.X, b.Y, b.Width, b.Height).Contains(point))) return;
        if (!viewport.Contains(point)) return;
        uint id;
#if PLAYER
        if (output!=null)
        {
            if (!output.Pick(point.X-viewport.Left,point.Y-viewport.Top,out id)) return;
        }
        else
#endif
        id = view.Pick(point.X - viewport.Left, point.Y - viewport.Top);
        if (World.PickAction(id) is Input immediate) { Act(immediate); return; }
        if (id == 0) { selected = World.Info.Actor; Changed(); return; }
        if (selected == World.Info.Cargo && World.PickCell(id) is Cell cell)
        {
            if (World.Place(cell) is Input command) Act(command);
            else Notice(T("occupied"));
            return;
        }
        selected = id; Changed();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        UseDevice(Device.Keyboard);
#if !PLAYER
        if (sourcePane!=null) { if (e.Button==MouseButtons.Left) SourceClick(e.Location); return; }
        if (sketch != null)
        {
            Guard(()=>StartStroke(e));
            return;
        }
        if (measuring)
        {
            if (e.Button==MouseButtons.Left) BeginRegion(e.Location);
            return;
        }
#endif
#if PLAYER
        if (GraphicsOpen && e.Button!=MouseButtons.Left) return;
#endif
        if (!World.Flat && e.Button == MouseButtons.Right) { dragging = true; lastMouse = e.Location; Capture = true; }
        if (e.Button == MouseButtons.Left) Guard(() => ClickAt(e.Location));
        base.OnMouseDown(e);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
#if !PLAYER
        if (sourcePane!=null) return;
        if (sketch != null)
        {
            if (sketch.Dragging) Guard(()=>ExtendStroke(e.Location));
            return;
        }
        if (measuring) { MoveRegion(e.Location); return; }
#endif
        if (dragging) { angle += (e.X - lastMouse.X) * .007f; lastMouse = e.Location; Changed(); }
        Cursor = dragging ? Cursors.SizeWE : OrderActionAt(e.Location)!=null || hits.Any(h => h.Rect.Contains(Local(e.Location))) || scrub.Contains(Local(e.Location)) ? Cursors.Hand : Cursors.Default;
        base.OnMouseMove(e);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
#if !PLAYER
        if (sourcePane!=null) return;
        if (sketch != null)
        {
            if (e.Button==MouseButtons.Left && sketch.Dragging)
            {
                Guard(()=>ExtendStroke(e.Location));
                sketch.Dragging=false;
                Capture=false;
            }
            return;
        }
        if (measuring)
        {
            if (e.Button==MouseButtons.Left) Guard(()=>EndRegion(e.Location));
            return;
        }
#endif
        if (e.Button == MouseButtons.Right) { dragging = false; Capture = false; }
        base.OnMouseUp(e);
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
#if !PLAYER
        if (sourcePane!=null) { SourceWheel(e); return; }
        if (measuring || sketch != null) return;
#endif
#if PLAYER
        if (GraphicsOpen) return;
#endif
        Wheel(Math.Sign(e.Delta));
        base.OnMouseWheel(e);
    }
    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Tab or Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Enter || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        Guard(() =>
        {
            UseDevice(Device.Keyboard);
#if !PLAYER
            if (SourceKey(e) || RouteKey(e) || RegionKey(e)) return;
#else
            if (GraphicsKey(e)) { e.SuppressKeyPress=true; return; }
#endif
            switch (e.KeyCode)
            {
#if PLAYER
                case Keys.F9 when Metrics?.Active == true: DiscardMetrics(); return;
#endif
                case Keys.Space: Toggle(); return;
                case Keys.Home: Camera(); return;
                case Keys.R: Restart(); return;
                case Keys.Escape: Navigate(UiButtons.Back); return;
                case Keys.Up:
                case Keys.Down:
                case Keys.Tab:
                    bool back = e.KeyCode == Keys.Up || (e.KeyCode == Keys.Tab && e.Shift);
                    Navigate(back?UiButtons.Previous:UiButtons.Next);
                    e.SuppressKeyPress=true;
                    return;
                case Keys.F2: CycleLocale(); return;
                case Keys.F3 when host != null && !World.Flat: CycleView(); return;
                case Keys.F4 when host != null && Design.Mode==0:
                    UpdateProject(Design.Overrides with { Bloom = !Design.Bloom }); return;
                case Keys.M: ToggleSound(); return;
                case Keys.L when !World.Flat: CycleLight(); return;
                case Keys.N when host != null && !World.Flat: CycleNavigation(); return;
                case Keys.T when host != null: showRoute = !showRoute; Invalidate(); return;
                case Keys.P when host != null: showPose = !showPose; Invalidate(); return;
                case Keys.V when host != null: showComparison = !showComparison; Invalidate(); return;
                case Keys.F5 when host != null: UpdateProject(new(), false, true); return;
                case Keys.Z when host != null && e.Control: UpdateProject(new(), true, true); return;
                case Keys.Q: angle -= .14f; Changed(); return;
                case Keys.E: angle += .14f; Changed(); return;
                case Keys.Oemplus: case Keys.Add: Wheel(1); return;
                case Keys.OemMinus: case Keys.Subtract: Wheel(-1); return;
                case Keys.Left when host != null: Seek(World.Tick - session.Hz); return;
                case Keys.Right when host != null: Seek(World.Tick + session.Hz); return;
                case Keys.F when host != null: Fork(); return;
                case Keys.S when host != null: Snapshot(); return;
                case Keys.Enter:
                    Navigate(UiButtons.Confirm); return;
            }
            foreach (var a in World.Actions) if (e.KeyCode.ToString() == a.Key) { Act(new(a.Id)); break; }
        });
        base.OnKeyDown(e);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (ClientSize.Width < 32 || ClientSize.Height < 32) return;
#if PLAYER
        if (output!=null)
        {
            PaintGraphics();
            return;
        }
#endif
        PaintBoard(e.Graphics, ClientSize.Width, ClientSize.Height);
#if !PLAYER
        DrawRegion(e.Graphics);
        DrawSketch(e.Graphics);
        DrawSource(e.Graphics);
#endif
    }
    internal static object Preview(Session s, Host h, int w, int height, Args a)
    {
        if (w is < 960 or > 4096 || height is < 540 or > 2160) throw new ArgumentException("Unsupported preview size");
        using var player = new Player(s, h, h.Project)
        {
            angle = a.Int("angle", 0) * MathF.PI / 180,
            zoom = Math.Clamp(a.Int("zoom", 100), 30, 400) / 100f,
            showRoute = a.Has("route"),
            showPose = a.Has("pose"),
            showComparison = a.Has("compare")
        };
        if (a.Get("focus") is string action)
        {
            if (!player.FocusOrder.Contains(action)) throw new InvalidDataException("Unavailable action focus: "+action);
            player.focused=action;
        }
        return player.CaptureBoard(h, w, height, a.Layers);
    }
    object CaptureBoard(Host h, int w, int height, bool layers)
    {
        using var bmp = new Bitmap(w, height);
        using var g = Graphics.FromImage(bmp);
        PaintBoard(g, w, height, true, layers);
#if PLAYER
        var overlay = new FrameOverlay(bmp.Width,bmp.Height,path => bmp.Save(path,System.Drawing.Imaging.ImageFormat.Png));
#else
        var overlay = sourcePane!=null ? SourceCapture(bmp,g,sourcePane)
            : sketch == null ? RegionCapture(bmp,g) : SketchCapture(bmp,g);
#endif
        return Frames.Store(session, h.State, World, view, angle, zoom, selected, overlay, viewport, elements.ToArray());
    }
}
