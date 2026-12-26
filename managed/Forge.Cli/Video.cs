#if !PLAYER
using System.Drawing.Imaging;
using System.Text.Json;

namespace Forge;

internal sealed partial class Player
{
    // One captured image per fixed simulation tick. Replay never advances the live writer.
    internal static object Video(Session s, Host host, Args args)
    {
        int width = args.Int("width", 1920), height = args.Int("height", 1080);
        if (width is < 960 or > 4096 || height is < 540 or > 2160 || (height | width) % 2 != 0)
            throw new ArgumentException("Expected even dimensions in 960x540..4096x2160");
        long start = args.Number("from") ?? 0, end = args.Number("to") ?? s.Game.Tick;
        if (start < 0 || end < start || end > s.Game.Tick) throw new ArgumentException("Choose a recorded interval");
        string dir = Path.Combine(host.State, "exports", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "clip.mp4");
        using var player = new Player(s, null, host.Project) { paused = false, angle = args.Int("angle", 0) * MathF.PI / 180, zoom = Math.Clamp(args.Int("zoom", 100), 30, 400) / 100f };
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        MovieEncoder.Encode(file, width, height, s.Hz, target =>
        {
            for (long tick = start; tick <= end; tick++)
            {
                player.historical = s.Read(s.Branch, tick);
                if (args.Has("ui"))
                {
                    player.refresh = true;
                    using (var g = Graphics.FromImage(bitmap)) player.PaintBoard(g, width, height);
                    Blit(bitmap, target);
                }
                else
                {
                    player.view.Render(player.World, width, height, angle: player.angle, zoom: player.zoom, ids: false, depth: false);
                    target.Write(player.view.Bgra);
                }
            }
        });
        var result = new
        {
            file,
            start,
            end,
            frames = end - start + 1,
            fps = s.Hz,
            width,
            height,
            branch = s.Branch,
            contract = s.Contract,
            lastHash = player.World.Hash(),
            ui = args.Has("ui"),
            design = host.Project.Design.Report,
            audio = false
        };
        Wire.Atomic(Path.Combine(dir, "clip.json"), JsonSerializer.SerializeToUtf8Bytes(result, Wire.Json));
        return result;
    }
    static unsafe void Blit(Bitmap image, Stream target)
    {
        var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (data.Stride != image.Width * 4) throw new InvalidDataException("Unexpected pixel layout");
            target.Write(new ReadOnlySpan<byte>((void*)data.Scan0, data.Stride * image.Height));
        }
        finally { image.UnlockBits(data); }
    }
}
#endif
