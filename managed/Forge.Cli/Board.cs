using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text.Json;

namespace Forge;

internal sealed partial class Player
{
    const int Ink = 0xEAF3F6, Quiet = 0xA7BEC9, Sun = 0xFFB05D, Deep = 0x0C1922, Line = 0x28414E, Slate = 0x1D3442;
    static Color Rgb(int n) => Color.FromArgb(n >> 16, n >> 8 & 255, n & 255);
    readonly List<Layout> elements = [];
    readonly OrderPanel orderPanel = new();
    void DrawOrder(Graphics g,bool developer,JsonElement actor,bool strict)
    {
        var state=PanelState.From(World,Design,selected,developer,actor);
        if (focused!=null && !FocusOrder.Contains(focused)) focused=null;
        var actions=World.Actions;
        if (device!=Device.Keyboard)
            actions=actions.Select(a=>a with { Key=device==Device.Controller && a.Id==focused?"A":"" }).ToArray();
        var layer=orderPanel.Paint(Design,state,scale,focused,actions,strict);
        int x=(int)Math.Round(ox+OrderPanel.X*scale),y=(int)Math.Round(oy+OrderPanel.Y*scale);
        orderOrigin=new(x,y);
        var before=g.Save();
        g.ResetTransform();
        // The layer already has GPU coverage. A second edge filter changes the top and left pixels.
        g.SmoothingMode=SmoothingMode.None;
        g.DrawImageUnscaled(layer,x,y);
        g.Restore(before);
        foreach (var e in orderPanel.Layout.Elements)
        {
            if (e.Node.Action is not string action) continue;
            var b=e.Bounds;
            elements.Add(new(e.Node.Enabled?e.Text!:"disabled."+action,x+b.X,y+b.Y,b.Width,b.Height));
        }
    }

    void PaintBoard(Graphics g, int w, int h, bool readDepth = false, bool layers = false)
    {
        int accent = Design.Accent;
        bool dev = host != null;
        var actor = JsonSerializer.SerializeToElement(World.Inspect(World.Info.Actor), Wire.Json);
        hits.Clear(); elements.Clear(); g.Clear(Rgb(0x142531));
        scale = Math.Min(w / 1440f, h / 810f); ox = (w - 1440 * scale) / 2; oy = (h - 810 * scale) / 2;
        RectangleF canvas = new(0, 79, 1076, 641);
        var dest = new Rectangle((int)ox, (int)(oy + canvas.Y * scale), (int)(canvas.Width * scale), (int)(canvas.Height * scale));
#if PLAYER
        if (output!=null)
        {
            viewport=dest;
            g.CompositingMode=CompositingMode.SourceCopy;
            g.FillRectangle(Brushes.Transparent,dest);
            g.CompositingMode=CompositingMode.SourceOver;
        }
        else
#endif
        if (refresh || dest != viewport || readDepth)
        {
            viewport = dest;
#if PLAYER
            long start = Metrics?.Timing == true ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            view.Render(World, dest.Width, dest.Height, selected, angle, zoom, true, readDepth, layers: layers);
#if PLAYER
            if (Metrics?.Timing == true) Metrics.Render(System.Diagnostics.Stopwatch.GetElapsedTime(start));
#endif
            refresh = false;
        }
#if PLAYER
        if (output==null)
#endif
            view.Draw(g, dest);
        if (dev && showRoute
#if !PLAYER
            && sketch==null
#endif
        ) Route(g, actor);
        if (dev && showPose && actor.TryGetProperty("pose",out var bones)) PoseOverlay(g,bones);
        var before = g.Save();
        g.TranslateTransform(ox, oy); g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        void Panel(float x, float y, float a, float b, int color, float r = 10)
        {
            using var brush = new SolidBrush(Rgb(color));
            if (r == 0) { g.FillRectangle(brush, x, y, a, b); return; }
            using var path = new GraphicsPath();
            path.AddRoundedRectangle(new RectangleF(x, y, a, b), new SizeF(r, r));
            g.FillPath(brush, path);
        }
        void TextAt(string text, float x, float y, float size, int color = Ink, bool bold = false, float width = 500, float height = 30, bool center = false)
        {
            using var font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(Rgb(color));
            using var sf = new StringFormat()
            {
                Alignment = center ? StringAlignment.Center : StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = height > size * 2 ? 0 : StringFormatFlags.NoWrap
            };
            g.DrawString(text, font, brush, new RectangleF(x, y, width, height), sf);
        }
        void BoundsOf(string label, float x, float y, float width, float height) =>
            elements.Add(new(label, (int)(ox + x * scale), (int)(oy + y * scale), (int)(width * scale), (int)(height * scale)));
        void Button(string caption, float x, float y, float width, float height, Action act, int bg = Slate, int fg = Ink, float size = 15)
        {
            Panel(x, y, width, height, bg, 8); hits.Add((new(x, y, width, height), act));
            BoundsOf(caption, x, y, width, height);
            TextAt(caption, x, y - 1, size, fg, true, width, height, true);
        }
        void Dot(float x, float y, float r, int color) { using var br = new SolidBrush(Rgb(color)); g.FillEllipse(br, x - r, y - r, 2 * r, 2 * r); }

        Panel(-ox / scale, -oy / scale, w / scale, 69 + oy / scale, Deep, 0);
        using (var brush = new SolidBrush(Rgb(accent)))
        {
            PointF[] glyph = [new(26, 21), new(60, 21), new(54, 29), new(36, 29), new(36, 33), new(51, 33), new(45, 41), new(36, 41), new(36, 50), new(26, 50)];
            g.FillPolygon(brush, glyph);
        }
        TextAt("FORGE", 69, 18, 21, Ink, true); Panel(166, 22, 1, 25, Line, 0);
        TextAt(World.Info.Name, 190, 17, 20, Ink, true, 160);
#if PLAYER
        if (output!=null)
            Button(Design.Locale=="ru" ? "Графика   F3" : "Graphics   F3",
                graphicsHeader.X,graphicsHeader.Y,graphicsHeader.Width,graphicsHeader.Height,ToggleGraphics,Slate,Ink,14);
#endif
        Button(Design.Locale == "ru" ? "EN" : "RU", 1009, 16, 56, 36, CycleLocale);
        Button(T("sound") + "  M", 884, 16, 114, 36, ToggleSound, audio.Enabled ? Slate : Line, audio.Enabled ? Ink : Quiet, 14);
        if (World is IProgressTrack track && (!dev || !showComparison))
        {
            var labels=track.Milestones;
            if (labels.Count is >=2 and <=6 && float.IsFinite(track.Progress))
            {
                Panel(22,610,473,91,Deep,13);
                BoundsOf("progress",22,610,473,91);
                TextAt(track.TrackCaption,41,614,13,Quiet,true,430);
                float current=Math.Clamp(track.Progress,0,1)*367;
                Panel(74,654,367,4,Line,0);
                if(current>0)Panel(74,654,current,4,accent,0);
                for(int i=0;i<labels.Count;i++)
                {
                    float offset=i*367f/(labels.Count-1);
                    Dot(74+offset,656,6,offset<=current+.001f?accent:Quiet);
                    TextAt(labels[i],25+offset,663,14,Ink,true,98,28,true);
                }
                Dot(74+current,656,8,Sun);
            }
        }
        if (dev)
        {
            TextAt(T("branch"), 360, 20, 12, Quiet, true);
            var branches = session.List().EnumerateArray().Select(b => b.GetProperty("branch").GetString()!).ToList();
            int start = Math.Max(0, branches.IndexOf(session.Branch) - 2);
            int k = 0;
            foreach (var name in branches.Skip(start).Take(5))
            {
                bool active = session.Branch == name;
                Button(name, 421 + k * 62, 16, 56, 36, () => Switch(name), active ? accent : Slate, active ? Deep : Ink); k++;
            }
            if (k==5) Button("+",731,16,36,36,Fork);
            else Button(T("add"), 432 + k * 62, 16, 101, 36, Fork);
#if !PLAYER
            Button(Russian?"Код   F8":"Code   F8",774,16,99,36,OpenSource,Slate,Ink,14);
#endif
        }
        Dot(1093, 34, 4, paused ? Sun : accent); TextAt(paused ? T("paused") : T("running"), 1105, 19, 15, Ink, true);
        Button(T("reset"), 1222, 16, 124, 36, Camera, Slate, Ink, 14);
        Button(T("restart"), 1354, 16, 68, 36, Restart, Slate, Ink, 14);

        string Field(string name)
        {
            try
            {
                var obs = JsonSerializer.SerializeToElement(World.Inspect(selected), Wire.Json);
                if (obs.TryGetProperty(name, out var val)) return val.ToString();
            }
            catch (ArgumentException) { }
            return "";
        }
#if PLAYER
        if (GraphicsOpen) DrawGraphicsMenu(g);
        else
#endif
        if (Design.Panel != null)
            DrawOrder(g,dev,actor,readDepth);
        else
        {
            Panel(1078, 85, 344, 619, Deep, 16);
            TextAt(T("task"), 1102, 100, 12, accent, true);
            TextAt(World.Info.Goal, 1102, 131, 21, Ink, true, 292, 60);
            Panel(1102, 206, 296, 1, Line, 0);
            TextAt(T("selected"), 1102, 218, 12, Quiet, true);
            TextAt(World.Label(selected), 1102, 246, 24, Ink, true, 270, 36);
            string obstacle = Field("blockedBy");
            int statusColor = World.Waiting ? Sun : accent;
            Dot(1109, 308, 5, statusColor); TextAt(World.Status, 1123, 292, 17, statusColor, true, 270);
            TextAt(selected == World.Info.Cargo ? T("tip.cargo") : World.Hint, 1102, 327, 16, Quiet, false, 292, 66);
            if (dev)
            {
                string target = Field("target");
                string details = obstacle != "" ? T("obstacle") + "  ·  ID " + obstacle : target != "" ? T("target") + "  ·  ID " + target : T("object") + "  ·  ID " + selected;
                TextAt(details, 1102, 397, 14, Ink, true, 285, 22);
                string source = Field("source");
                TextAt(source, 1102, 420, 13, Quiet, false, 292, 23);
            }
            Panel(1102, 457, 296, 1, Line, 0);
            TextAt(T("delivered"), 1102, 468, 16, Quiet); TextAt(World.Score.ToString("D2"), 1350, 465, 22, Ink, true, 46, 34, true);
            int row = 0;
            var card = Design.Card;
            foreach (var actionId in VisibleActions)
            {
                var a = World.Actions.Single(action => action.Id == actionId);
                bool primary = World.Waiting ? a.Id == card.Waiting : a.Id == card.Primary;
                float y = 514 + row * (card.ActionHeight + card.ActionGap);
                if (focused == a.Id)
                    Panel(1098, y - 4, 304, card.ActionHeight + 8, Sun, 10);
                if (World.CanApply(a.Id)) Button(a.Title + "    " + a.Key, 1102, y, 296, card.ActionHeight, () => Act(new(a.Id)), primary ? accent : Slate, primary ? Deep : Ink, card.ActionSize);
                else
                {
                    Panel(1102, y, 296, card.ActionHeight, 0x152934, 8);
                    TextAt(a.Title + "    " + a.Key, 1102, y - 1, card.ActionSize, Quiet, false, 296, card.ActionHeight, true);
                    BoundsOf("disabled." + a.Id, 1102, y, 296, card.ActionHeight);
                }
                row++;
            }
        }
        if (dev)
        {
            if (!World.Flat)
            {
                Button(T(Design.Light) + "   L", 22, 83, 115, 35, CycleLight, Slate, Ink, 14);
                if (World is IStreamedScene)
                {
                    Panel(146,83,93,35,Deep,8);
                    TextAt(actor.TryGetProperty("district",out var district)?"#"+district.ToString():"3D",146,83,14,accent,true,93,35,true);
                    BoundsOf("district",146,83,93,35);
                }
                else Button((Design.Navigation == "bfs" ? "BFS" : "A*") + "   N", 146, 83, 93, 35, CycleNavigation, Slate, Ink, 14);
                string[] modes = Design.Locale=="ru" ? ["Цвет","Нормали","Глубина","Контакт","Свет"] : ["Color","Normals","Depth","Contact","Lighting"];
                Button(modes[Design.Mode]+"   F3", 910,83,145,35,CycleView,Design.Mode==0?Slate:accent,Design.Mode==0?Ink:Deep,14);
            }
            else TextAt(Field("solver"),22,86,16,accent,true,211);
            if (Design.Mode==0)
            {
                bool compact=actor.TryGetProperty("pose",out _);
                Button(compact?"F4":Design.Locale=="ru"?"Свечение   F4":"Bloom   F4",compact?842:705,83,compact?59:174,35,
                    ()=>UpdateProject(Design.Overrides with {Bloom=!Design.Bloom}),Design.Bloom?accent:Slate,Design.Bloom?Deep:Ink,14);
            }
            Button(T("route") + "   T", 248, 83, 143, 35, () => { showRoute = !showRoute; Invalidate(); }, showRoute ? accent : Slate, showRoute ? Deep : Ink, 14);
            Button(T("compare") + "   V", 400, 83, 143, 35, () => { showComparison = !showComparison; Invalidate(); }, showComparison ? accent : Slate, showComparison ? Deep : Ink, 14);
            Button(T("reload") + "   F5", 552, 83, 142, 35, () => UpdateProject(new(), false, true), Slate, Ink, 14);
            if (actor.TryGetProperty("pose", out _))
                Button(Design.Locale=="ru"?"Скелет   P":"Skeleton   P",705,83,130,35,()=>{showPose=!showPose;Invalidate();},showPose?accent:Slate,showPose?Deep:Ink,14);
            if (actor.TryGetProperty("search", out var search) && search.TryGetProperty("expanded", out var expanded))
            {
                Panel(841,124,214,27,Deep,6);
                TextAt(expanded.GetInt32() + "  ·  " + T("visited"), 849, 123, 13, Quiet, false, 199, 28,true);
                BoundsOf("expanded",841,124,214,27);
            }
            if (showComparison)
            {
                Panel(20, 568, 1037, 138, Deep, 13);
                BoundsOf("comparison", 20, 568, 1037, 138);
                TextAt(T("comparison"), 40, 576, 12, accent, true, 420);
                var branches = session.List().EnumerateArray().Select(e => e.GetProperty("branch").GetString()!).ToArray();
                var current = session.Branch;
                var peer = branches.FirstOrDefault(b => b != current);
                if (peer == null) TextAt(T("noBranch"), 40, 650, 15, Quiet);
                int y = 610;
                foreach (var name in new[] { current, peer })
                {
                    if (name == null) continue;
                    var game = name == current ? World : session.Read(name);
                    Panel(39, y, 34, 32, name == current ? accent : Slate, 7);
                    TextAt(name, 39, y, 14, name == current ? Deep : Ink, true, 34, 32, true);
                    TextAt(T("step") + " " + game.Tick, 85, y, 13, Quiet, true, 87);
                    TextAt(game.Status, 179, y, 15, game.Waiting ? Sun : Ink, true, 214);
                    TextAt(T("delivered") + "  " + game.Score, 389, y, 14, Quiet, false, 154);
                    y += 41;
                }
                Panel(548, 583, 1, 105, Line, 0);
                TextAt(T("review"), 571, 576, 12, accent, true, 405);
                if (actor.TryGetProperty("history", out var history))
                {
                    y = 604;
                    foreach (var evt in history.EnumerateArray().TakeLast(3))
                    {
                        string key = evt.GetProperty("action").GetString()!;
                        TextAt(evt.GetProperty("tick").ToString(), 571, y, 14, Quiet, true, 73);
                        TextAt(T(key), 647, y, 14, Ink, false, 385); y += 29;
                    }
                }
            }
        }
        else if (!World.Flat) Button(T(Design.Light) + "   L", 22, 83, 115, 35, CycleLight, Slate, Ink, 14);
        if (note != "")
        {
            Panel(120, 126, 830, 46, Deep, 10); TextAt(note, 133, 130, 16, Sun, true, 804, 38, true);
        }
        else if (!dev)
        {
#if PLAYER
            if (output!=null)
            {
                Panel(145,83,540,35,Deep,8);
                BoundsOf("camera-hint",145,83,540,35);
            }
#endif
            TextAt(T("camera"), 155, 87, 14, Quiet, false, 780, 26);
        }
        Panel(19, 720, 1403, 73, Deep, 14);
        Button(paused ? T("play") : T("pause"), 34, 734, 93, 45, Toggle, accent, Deep, 16);
        Button(speed + "×", 136, 734, 57, 45, () => { speed = speed == 1 ? 2 : speed == 2 ? 4 : 1; Invalidate(); });
        string time = TimeSpan.FromSeconds((double)World.Tick / session.Hz).ToString(@"hh\:mm\:ss\.ff");
        TextAt(time, 211, 730, 18, Ink, true, 152);
        TextAt(T("step") + "  " + World.Tick, 212, 755, 12, Quiet, true);
        if (dev)
        {
            scrub = new(376, 728, 682, 55);
            float pos = 376 + 682 * (float)(World.Tick / (double)Math.Max(1L, session.Game.Tick));
            Panel(376, 754, 682, 4, Line, 2); Panel(376, 754, Math.Max(1, pos - 376), 4, accent, 0);
            foreach (var b in session.List().EnumerateArray()) if (b.GetProperty("branch").GetString() == session.Branch)
                foreach (var snap in b.GetProperty("points").EnumerateArray())
                    Dot(376 + 682 * snap.GetProperty("tick").GetInt64() / (float)Math.Max(1L, session.Game.Tick), 756, 4, Sun);
            Dot(pos, 756, 8, Ink);
            string timeline=seek.HasValue ? T("history") : T("timeline");
#if !PLAYER
            timeline+=Design.Locale=="ru"?"   ·   F6  Область":"   ·   F6  Region";
            if (World is IGridRouteEditor) timeline+=Design.Locale=="ru"?"   ·   F7  Путь":"   ·   F7  Draw path";
#endif
            TextAt(timeline, 375, 727, 12, Quiet, false, 430, 21);
            Button(seek.HasValue ? T("live") : T("snapshot") + "    S", 1081, 734, 149, 45, () => { if (seek.HasValue) { ToLive(); Changed(); } else Snapshot(); });
            Button(T("newBranch") + "   F", 1240, 734, 163, 45, Fork);
        }
        else
        {
            int hintWidth = 850;
#if PLAYER
            if (Metrics?.Active == true)
            {
                hintWidth = 750;
                Button(Design.Locale == "ru" ? "Отключить сбор   F9" : "Stop collection   F9",
                       1160, 734, 243, 45, DiscardMetrics, Slate, Ink);
            }
#endif
            if (device!=Device.Touch)
                TextAt(T(device==Device.Controller?"pad":"controls"), 388, 740, 16, Quiet, false, hintWidth);
        }
        if (dev && focused!=null && device!=Device.Touch)
            TextAt(T(device==Device.Controller?"pad":"focus"), 812, 726, 12, Quiet, false, 240, 24);
        if (dev) BoundsOf("timeline", scrub.X, scrub.Y, scrub.Width, scrub.Height);
        BoundsOf("toolbar", 0, 0, 1440, 69);
        BoundsOf("inspector", 1078, 85, 344, 619);
        BoundsOf("playback", 19, 720, 1403, 73);
        if (note != "") BoundsOf("notification", 120, 126, 830, 46);
        g.Restore(before);
    }
}
