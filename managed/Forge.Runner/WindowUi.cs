using System.Runtime.InteropServices;
using System.Text.Json;
using Forge.UI;

namespace Forge;

// Keep the same actions, layout, focus, theme and GPU composition as Studio.
// SDL_ttf supplies glyph coverage only. No font or SDL binary is bundled.
internal sealed class WindowUi : IDisposable
{
    readonly Dictionary<(int Size, bool Bold), nint> fonts = [];
    readonly UiRenderer renderer = new();
    byte[] mask = [], bgra = [];
    readonly string regular, bold;
    readonly UiTemplate fallback;
    public WindowUi()
    {
        (regular, bold) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeui.ttf"),
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeuib.ttf"))
            : OperatingSystem.IsMacOS()
                ? ("/System/Library/Fonts/Supplemental/Arial.ttf", "/System/Library/Fonts/Supplemental/Arial Bold.ttf")
                : ("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf");
        using var stream = typeof(WindowUi).Assembly.GetManifestResourceStream("Forge.Default.panel.json")!;
        fallback = JsonSerializer.Deserialize<UiTemplate>(stream, Wire.Json)!;
    }

    internal UiLayout Order(StudioDesign design, PanelState state, float scale, IReadOnlyList<ActionSpec> actions)
        => OrderPanel.Bind(design, state, scale, actions, design.Text, fallback);

    internal static UiLayout Strip(StudioDesign design, UiRect rect, float scale, UiNode[] nodes)
    {
        var row = new UiNode("row", "row") { Children = nodes, Gap = 14, PadX = 12, PadY = 8, Fill = "#0C1922", Radius = 10 };
        var focus = nodes.Where(n => n.Action != null).Select(n => n.Action!).ToArray();
        return new UiLayout(new UiTemplate(1, [], row), rect.Width, rect.Height, scale,
            new Dictionary<string, string>(), design.Text, new Dictionary<string, UiNode>(), focus);
    }

    internal static UiNode Label(string id, string text, int length, int size, bool bold = false, string color = "#EAF3F6")
        => new(id, "text") { Length = length, Text = text, Size = size, Bold = bold, Color = color };

    internal static UiNode Button(string id, string caption, int length) =>
        new(id, "button") { Length = length, Action = id, Text = caption, Size = 16, PadX = 8, Align = "center",
                            Bold = true, Fill = "#1D3442", Color = "#EAF3F6", Radius = 7 };

    internal void Paint(StreamingLayer layer, UiLayout layout, string? focus = null,
        DirectWindow? direct = null, UiRect region = default)
    {
        // Upload copies into the layer before the next panel is painted.
        // Share scratch buffers across the card, header and footer.
        int count = checked(layout.Width * layout.Height);
        if (mask.Length < count)
        {
            mask = new byte[count];
            bgra = new byte[checked(count * 4)];
        }
        var coverage = mask.AsSpan(0, count);
        coverage.Clear();
        var pixels = bgra.AsSpan(0, count * 4);
        foreach (var e in layout.Elements)
            if (!string.IsNullOrEmpty(e.Text)) Glyphs(layout, e, coverage);
        renderer.Render(layout, coverage, pixels, focus);
        // UI pixels are premultiplied. Lay transparent corners over the window clear colour.
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int inverse = 255 - pixels[i + 3];
            if (inverse == 0) continue;
            pixels[i] += (byte)(18 * inverse / 255);
            pixels[i + 1] += (byte)(13 * inverse / 255);
            pixels[i + 2] += (byte)(6 * inverse / 255);
            pixels[i + 3] = 255;
        }
        if (direct!=null) direct.Paint(region,pixels,layout.Width,layout.Height);
        else layer.Upload(pixels, layout.Width, layout.Height);
    }

    unsafe void Glyphs(UiLayout layout, UiElement e, Span<byte> coverage)
    {
        var r = e.Content;
        int target = Math.Max(6, (int)Math.Round(e.Node.Size * layout.Scale));
        for (int size = target; size >= Math.Min(target, Math.Max(6, (int)(10 * layout.Scale))); size--)
        {
            var key = (size, e.Node.Bold);
            if (!fonts.TryGetValue(key, out nint font))
            {
                string file = e.Node.Bold ? bold : regular;
                if (!File.Exists(file)) throw new FileNotFoundException("Missing system font " + file);
                fonts[key] = font = Sdl.Require(Sdl.TTF_OpenFont(file, size));
            }
            nint raw = Sdl.Require(Sdl.TTF_RenderUTF8_Blended_Wrapped(font, e.Text!, 0xffffffff, e.Node.Wrap ? (uint)r.Width : 0));
            try
            {
                var surface = Marshal.PtrToStructure<Sdl.Surface>(raw);
                if (surface.Width > r.Width || surface.Height > r.Height) continue;
                if (Marshal.ReadInt32(surface.Format) != Sdl.Argb8888 || surface.Pitch < surface.Width * 4)
                    throw new InvalidDataException("Expected 32-bit SDL_ttf coverage");
                int x = r.X + (e.Node.Align switch
                {
                    "center" => (r.Width - surface.Width) / 2, "right" => r.Width - surface.Width, _ => 0
                });
                int y = r.Y + (r.Height - surface.Height) / 2;
                for (int row = 0; row < surface.Height; row++)
                {
                    var src = (byte*)surface.Pixels + row * surface.Pitch;
                    var dest = coverage.Slice((y + row) * layout.Width + x, surface.Width);
                    for (int col = 0; col < dest.Length; col++) dest[col] = src[4 * col + 3];
                }
                return;
            }
            finally { Sdl.SDL_FreeSurface(raw); }
        }
        throw new InvalidDataException("Text does not fit in UI node " + e.Node.Id);
    }

    public void Dispose()
    {
        foreach (var font in fonts.Values) Sdl.TTF_CloseFont(font);
        fonts.Clear();
    }
}
