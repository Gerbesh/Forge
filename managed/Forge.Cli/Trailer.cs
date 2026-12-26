#if !PLAYER
#if WINDOWS
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
#endif
using System.Text;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge;

// Cut a replay without opening a live host or saving a new session.
internal static partial class Trailer
{
    sealed record Camera(float Angle, float Zoom, float X, float Y, float Z)
    {
        public void Validate(bool flat)
        {
            if (!(Angle is >= -720 and <= 720 && Zoom is >= 30 and <= 400 &&
                  X is >= -10000 and <= 10000 && Y is >= -10000 and <= 10000 && Z is >= -10000 and <= 10000))
                throw new InvalidDataException("Camera outside the supported range");
            if (flat && (Angle != 0 || Z != 0))
                throw new InvalidDataException("A flat scene accepts only XY pan and zoom");
        }

        public Camera Interpolate(Camera end, float t)
        {
            if (t <= 0) return this;
            if (t >= 1) return end;
            float Mix(float a, float b) => a + (b - a) * t;
            return new(Mix(Angle, end.Angle), Mix(Zoom, end.Zoom), Mix(X, end.X), Mix(Y, end.Y), Mix(Z, end.Z));
        }
    }

    sealed record Caption(string Ru, string En);
    sealed record Cut(string Id, string Branch, long From, long To, int Frames, int Still,
                      Camera Start, Camera End, Caption? Caption = null, bool Smooth = true)
    {
        public long Tick(int i)
        {
            // Fraction of the recorded interval, round to the nearest tick without overflowing.
            int span = Frames - 1;
            if (span == 0) return From;
            long delta = To - From;
            return From + delta / span * i + (delta % span * i + span / 2) / span;
        }

        public Camera Pose(int i)
        {
            float t = Frames == 1 ? 0 : (float)i / (Frames - 1);
            return Start.Interpolate(End, Smooth ? t * t * (3 - 2 * t) : t);
        }
    }

    sealed record Plan(int Schema, string Game, int Fps, Cut[] Shots);
    sealed record Keyframe(string Id, string Branch, int FirstFrame, int Frames, int StillFrame, long Tick,
                           Camera Camera, string WorldHash, string Image, string Pixels);

    static Plan Read(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length is < 1 or > 131072) throw new InvalidDataException("Expected 1..131072 bytes of shot data");
        var plan = JsonSerializer.Deserialize<Plan>(stream, new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true, MaxDepth = 8
        });
        if (plan is not { Schema: 1, Fps: >= 1 and <= 60, Shots.Length: >= 1 and <= 64 })
            throw new InvalidDataException("Expected schema 1 with 1..64 shots and 1..60 fps");
        return plan;
    }

    static int Validate(Plan plan, Timeline<IGame> recording)
    {
        int count = 0;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var heads = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var cut in plan.Shots)
        {
            if (cut == null || !ids.Add(Check.Id(cut.Id, 48))) throw new InvalidDataException("Invalid or duplicate shot");
            if (!heads.TryGetValue(Check.Id(cut.Branch), out long head))
                heads[cut.Branch] = head = recording.Read(cut.Branch).Tick;
            if (cut.From < 0 || cut.To < cut.From || cut.To > head || cut.Frames is < 1 or > 36000 ||
                cut.Still < 0 || cut.Still >= cut.Frames ||
                cut.Frames == 1 && (cut.From != cut.To || cut.Start != cut.End))
                throw new InvalidDataException("Invalid shot interval or still: " + cut.Id);
            cut.Start.Validate(recording.Game.Flat);
            cut.End.Validate(recording.Game.Flat);
            if (cut.Caption is { } caption)
                foreach (string line in new[] { caption.Ru, caption.En })
                    if (string.IsNullOrWhiteSpace(line) || line.Length > 90 || line.Any(char.IsControl))
                        throw new InvalidDataException("Expected a single caption in both locales for " + cut.Id);
            count += cut.Frames;
        }
        if (count > plan.Fps * 600) throw new InvalidDataException("Maximum trailer length is ten minutes");
        return count;
    }

    static void Subtitles(Plan plan, string staging, string language)
    {
        string Stamp(int frame)
        {
            long ms = ((long)frame * 1000 + plan.Fps / 2) / plan.Fps;
            return FormattableString.Invariant($"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00}.{ms % 1000:000}");
        }
        var file = new StringBuilder("WEBVTT\n\n");
        int start = 0;
        for (int i = 0; i < plan.Shots.Length; i++)
        {
            var shot = plan.Shots[i];
            int end = start + shot.Frames;
            if (shot.Caption is { } caption)
            {
                while (i + 1 < plan.Shots.Length && plan.Shots[i + 1].Caption == caption)
                    end += plan.Shots[++i].Frames;
                string text = language == "ru" ? caption.Ru : caption.En;
                file.Append(Stamp(start)).Append(" --> ").Append(Stamp(end)).Append('\n')
                    .Append(text.Replace("&","&amp;").Replace("<","&lt;").Replace(">","&gt;")).Append("\n\n");
            }
            start = end;
        }
        File.WriteAllText(Path.Combine(staging, $"trailer.{language}.vtt"), file.ToString());
    }

#if WINDOWS
    const string DefaultCaptions = "burn";
    // Draw directly into the same BGRA frame used by the PNG writer and encoder.
    static unsafe void Title(View view, string text)
    {
        fixed (byte* pixels = view.Bgra)
        {
            using var image = new Bitmap(view.Width, view.Height, 4 * view.Width, PixelFormat.Format32bppArgb, (IntPtr)pixels);
            using var g = Graphics.FromImage(image);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.ScaleTransform(view.Width / 1920f, view.Height / 1080f);
            using var gradient = new LinearGradientBrush(new Rectangle(0, 765, 1920, 315),
                Color.FromArgb(0, 5, 15, 24), Color.FromArgb(235, 5, 15, 24), LinearGradientMode.Vertical);
            g.FillRectangle(gradient, 0, 765, 1920, 315);
            using var stripe = new SolidBrush(Color.FromArgb(100, 235, 208));
            g.FillRectangle(stripe, 92, 925, 8, 63);
            for (int size = 56; size >= 32; size -= 2)
            {
                using var font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
                if (g.MeasureString(text, font).Width > 1690) continue;
                g.DrawString(text, font, Brushes.White, 119, 956 - font.GetHeight(g) * .5f);
                return;
            }
            throw new InvalidDataException("Caption exceeds the safe title area");
        }
    }

#else
    const string DefaultCaptions = "vtt";
#endif

    static Keyframe? Frame(View view, Timeline<IGame> recording, Cut cut, int index, int offset, string? burnLocale)
    {
        long tick = cut.Tick(index);
        var world = recording.Read(cut.Branch, tick);
        if (world.Tick != tick) throw new InvalidDataException("Replay missed the requested tick");
        var camera = cut.Pose(index);
        view.Render(world, view.Width, view.Height, angle: camera.Angle * MathF.PI / 180, zoom: camera.Zoom / 100,
                    pan: new Vector3(camera.X, camera.Y, camera.Z), ids: false, depth: false);
#if WINDOWS
        if (burnLocale != null && cut.Caption is { } text) Title(view, burnLocale == "ru" ? text.Ru : text.En);
#endif
        if (index != cut.Still) return null;
        return new(cut.Id, cut.Branch, offset, cut.Frames, offset + index, tick, camera, world.Hash(),
            $"shot-{cut.Id}.png", Wire.Digest(view.Bgra));
    }

    internal static object Run(string root, string state, Args args)
    {
        bool render = args[1] == "render";
        if (!render && args[1] is not ("check" or "preview")) throw new ArgumentException("Expected trailer check, preview or render");
        args.Expect(3, "project", "session", "width", "height", "locale", "light", "bloom", "shading", "expect", "captions", "sound");
        bool effects = args.Get("sound") switch
        {
            null or "off" => false, "effects" => true,
            _ => throw new ArgumentException("Expected --sound effects or off")
        };
        string captions = args.Get("captions") ?? DefaultCaptions;
        if (captions != "vtt" && captions != DefaultCaptions)
            throw new ArgumentException("Expected --captions vtt, or burn in Windows Studio");
        if (!render && args.Has("expect")) throw new ArgumentException("--expect applies only to render");
        int width = args.Int("width", 1920), height = args.Int("height", 1080);
        if (width is < 960 or > 3840 || width * 9 != (long)height * 16 || height % 2 != 0)
            throw new ArgumentException("Expected even 16:9 dimensions from 960x540 to 3840x2160");
        var plan = Read(args[2]);
        using var project = new Project(root, Preferences.From(args));
        if (project.Id != plan.Game) throw new InvalidDataException("Trailer belongs to another game");
        string name = Path.GetFileName(state);
        using var recording = Timeline<IGame>.Open(Path.Combine(state, "session.json"), name, settings =>
        {
            if (settings.Hz != project.Hz || settings.Seed != project.Seed)
                throw new InvalidDataException("Recording settings do not match");
            return (project.Create, project.Contract);
        });
        int frames = Validate(plan, recording);
        if (args[1] == "check")
            return new { project.Id, recording.Contract, frames, plan.Fps, width, height, captions, audio = effects,
                shots = plan.Shots.Select(s => new { s.Id, s.Branch, tick = s.Tick(s.Still),
                    hash = recording.Read(s.Branch, s.Tick(s.Still)).Hash() }).ToArray() };
        string? burnLocale = captions == "burn" ? project.Design.Locale : null;
        var view = new View { Design = project.Design, Width = width, Height = height };
        var stills = new List<Keyframe>();
        string folder = Path.Combine(state, "exports", "trailer-" + Guid.NewGuid().ToString("N"));
        string staging = folder + ".tmp";
        Directory.CreateDirectory(staging);
        try
        {
            int offset = 0;
            foreach (var shot in plan.Shots)
            {
                var still = Frame(view, recording, shot, shot.Still, offset, burnLocale)!;
                view.Png(Path.Combine(staging, still.Image));
                stills.Add(still);
                offset += shot.Frames;
            }
            string recordingHash = Wire.Digest(JsonSerializer.SerializeToUtf8Bytes(recording.Dump(), Wire.Json));
            string? wave = effects ? Path.Combine(staging, "effects.wav") : null;
            var track = wave == null ? null : Soundtrack(plan, recording, frames, wave);
            // Existing silent storyboards keep their original fingerprints.
            object proof = track == null
                ? new { plan, project.Contract, recordingHash, width, height, captions, design = project.Design.Report, stills }
                : new { plan, project.Contract, recordingHash, width, height, captions, design = project.Design.Report, stills, track };
            string fingerprint = Wire.Digest(JsonSerializer.SerializeToUtf8Bytes(proof, Wire.Json));
            if (args.Get("expect") is string expected && fingerprint != expected)
                throw new InvalidDataException("Trailer changed. Review the current storyboard");
            if (captions == "vtt")
            {
                Subtitles(plan, staging, "ru");
                Subtitles(plan, staging, "en");
            }
            string? videoHash = null;
            if (render)
            {
                string movie = Path.Combine(staging, "trailer.mp4");
                MovieEncoder.Encode(movie, width, height, plan.Fps, target =>
                {
                    for (int j = 0; j < plan.Shots.Length; j++)
                    {
                        var shot = plan.Shots[j];
                        var approved = stills[j];
                        for (int i = 0; i < shot.Frames; i++)
                        {
                            var current = Frame(view, recording, shot, i, approved.FirstFrame, burnLocale);
                            if (current != null && current != approved)
                                throw new InvalidDataException("Keyframe failed to reproduce: " + shot.Id);
                            target.Write(view.Bgra);
                        }
                    }
                }, wave);
                using var input = File.OpenRead(movie);
                videoHash = Convert.ToHexString(SHA256.HashData(input));
            }
            var report = new { fingerprint, frames, plan.Fps, width, height, audio = effects, rendered = render,
                video = render ? "trailer.mp4" : null, videoHash, proof };
            Wire.Atomic(Path.Combine(staging, "trailer.json"), JsonSerializer.SerializeToUtf8Bytes(report, Wire.Json));
            Directory.Move(staging, folder);
            return new { folder, fingerprint, frames, plan.Fps, width, height, captions, audio = effects, track, rendered = render,
                file = render ? Path.Combine(folder, "trailer.mp4") : null, videoHash, stills };
        }
        catch
        {
            // The folder is unique to this attempt. Never publish partial clips.
            Directory.Delete(staging, true);
            throw;
        }
    }
}
#endif
