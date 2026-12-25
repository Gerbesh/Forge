using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text.Json;

namespace Forge;

internal sealed partial class Player
{
    const int Ink = 0xEAF3F6, Quiet = 0xA7BEC9, Aqua = 0x5DE4D1, Sun = 0xFFB05D, Deep = 0x0C1922, Line = 0x28414E, Slate = 0x1D3442;
    static Color Rgb(int n) => Color.FromArgb(n >> 16, n >> 8 & 255, n & 255);
    readonly List<Layout> elements = [];
    void PaintBoard(Graphics g, int w, int h, bool readDepth = false)
    {
        hits.Clear(); elements.Clear(); g.Clear(Rgb(0x142531));
        scale = Math.Min(w / 1440f, h / 810f); ox = (w - 1440 * scale) / 2; oy = (h - 810 * scale) / 2;
        RectangleF canvas = new(0, 79, 1076, 641);
        var dest = new Rectangle((int)ox, (int)(oy + canvas.Y * scale), (int)(canvas.Width * scale), (int)(canvas.Height * scale));
        if (refresh || dest != viewport || readDepth)
        {
            viewport = dest;
            view.Render(World, dest.Width, dest.Height, selected, angle, zoom, true, readDepth);
            refresh = false;
        }
        view.Draw(g, dest);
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
        bool dev = host != null;
        Panel(-ox / scale, -oy / scale, w / scale, 69 + oy / scale, Deep, 0);
        using (var brush = new SolidBrush(Rgb(Aqua)))
        {
            PointF[] glyph = [new(26, 21), new(60, 21), new(54, 29), new(36, 29), new(36, 33), new(51, 33), new(45, 41), new(36, 41), new(36, 50), new(26, 50)];
            g.FillPolygon(brush, glyph);
        }
        TextAt("FORGE", 69, 18, 21, Ink, true); Panel(166, 22, 1, 25, Line, 0);
        TextAt(World.Info.Name, 190, 17, 20, Ink, true);
        if (dev)
        {
            TextAt("ВЕТКА", 360, 20, 12, Quiet, true);
            var branches = session.List().EnumerateArray().Select(b => b.GetProperty("branch").GetString()!).ToList();
            int start = Math.Max(0, branches.IndexOf(session.Branch) - 2);
            int k = 0;
            foreach (var name in branches.Skip(start).Take(5))
            {
                bool active = session.Branch == name;
                Button(name, 421 + k * 62, 16, 56, 36, () => Switch(name), active ? Aqua : Slate, active ? Deep : Ink); k++;
            }
            Button("+  Ветка", 432 + k * 62, 16, 101, 36, Fork);
        }
        Dot(1093, 34, 4, paused ? Sun : Aqua); TextAt(paused ? "Пауза" : "В работе", 1105, 19, 15, Ink, true);
        Button("Сбросить вид", 1222, 16, 124, 36, Camera, Slate, Ink, 14);
        Button("Заново", 1354, 16, 68, 36, Restart, Slate, Ink, 14);

        Panel(1078, 85, 344, 619, Deep, 16);
        TextAt("ЗАДАНИЕ", 1102, 100, 12, Aqua, true);
        TextAt(World.Info.Goal, 1102, 131, 21, Ink, true, 292, 60);
        Panel(1102, 206, 296, 1, Line, 0);
        TextAt("ВЫБРАНО", 1102, 218, 12, Quiet, true);
        TextAt(World.Label(selected), 1102, 246, 24, Ink, true, 270, 36);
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
        string obstacle = Field("blockedBy");
        int statusColor = World.Waiting ? Sun : Aqua;
        Dot(1109, 308, 5, statusColor); TextAt(World.Status, 1123, 292, 17, statusColor, true, 270);
        TextAt(selected == World.Info.Cargo ? "Нажмите на свободную клетку пола, чтобы переставить ящик." : World.Hint, 1102, 327, 16, Quiet, false, 292, 66);
        if (dev)
        {
            string target = Field("target");
            string details = obstacle != "" ? "Преграда  ·  ID " + obstacle : target != "" ? "Цель  ·  ID " + target : "Объект  ·  ID " + selected;
            TextAt(details, 1102, 397, 14, Ink, true, 285, 22);
            string source = Field("source");
            TextAt(source, 1102, 420, 13, Quiet, false, 292, 23);
        }
        Panel(1102, 457, 296, 1, Line, 0);
        TextAt("Доставлено", 1102, 468, 16, Quiet); TextAt(World.Score.ToString("D2"), 1350, 465, 22, Ink, true, 46, 34, true);
        int row = 0;
        foreach (var a in World.Actions.Where(action => !action.TakesCell).Take(3))
        {
            bool primary = World.Waiting ? row == 1 : row == 0;
            Button(a.Title + "    " + a.Key, 1102, 514 + row * 56, 296, 47, () => Act(new(a.Id)), primary ? Aqua : Slate, primary ? Deep : Ink, 16);
            row++;
        }
        if (note != "")
        {
            Panel(120, 87, 830, 46, Deep, 10); TextAt(note, 133, 91, 16, Sun, true, 804, 38, true);
        }
        else TextAt("ПКМ   Поворот     /     Колесо   Масштаб     /     ЛКМ   Выбор", 28, 78, 13, Quiet, false, 620, 26);
        Panel(19, 720, 1403, 73, Deep, 14);
        Button(paused ? "Пуск" : "Пауза", 34, 734, 93, 45, Toggle, Aqua, Deep, 16);
        Button(speed + "×", 136, 734, 57, 45, () => { speed = speed == 1 ? 2 : speed == 2 ? 4 : 1; Invalidate(); });
        string time = TimeSpan.FromSeconds((double)World.Tick / session.Hz).ToString(@"hh\:mm\:ss\.ff");
        TextAt(time, 211, 730, 18, Ink, true, 152);
        TextAt("ШАГ  " + World.Tick, 212, 755, 12, Quiet, true);
        if (dev)
        {
            scrub = new(376, 728, 682, 55);
            float pos = 376 + 682 * (float)(World.Tick / (double)Math.Max(1L, session.Game.Tick));
            Panel(376, 754, 682, 4, Line, 2); Panel(376, 754, Math.Max(1, pos - 376), 4, Aqua, 0);
            foreach (var b in session.List().EnumerateArray()) if (b.GetProperty("branch").GetString() == session.Branch)
                foreach (var snap in b.GetProperty("points").EnumerateArray())
                    Dot(376 + 682 * snap.GetProperty("tick").GetInt64() / (float)Math.Max(1L, session.Game.Tick), 756, 4, Sun);
            Dot(pos, 756, 8, Ink);
            TextAt(seek.HasValue ? "Просмотр истории. Действие создаст ветку." : "Нажмите на шкалу для перемотки", 375, 727, 12, Quiet, false, 510, 21);
            Button(seek.HasValue ? "К текущему" : "Снимок    S", 1081, 734, 149, 45, () => { if (seek.HasValue) { ToLive(); Changed(); } else Snapshot(); });
            Button("Новая ветка   F", 1240, 734, 163, 45, Fork);
        }
        else
        {
            TextAt("Пробел   Пауза       /       Q  E   Камера       /       R   Заново", 388, 740, 16, Quiet, false, 850);
        }
        if (dev) BoundsOf("timeline", scrub.X, scrub.Y, scrub.Width, scrub.Height);
        BoundsOf("toolbar", 0, 0, 1440, 69);
        BoundsOf("inspector", 1078, 85, 344, 619);
        BoundsOf("playback", 19, 720, 1403, 73);
        if (note != "") BoundsOf("notification", 120, 87, 830, 46);
        g.Restore(before);
    }
}
