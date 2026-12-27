using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge;

internal record Preferences(string? Locale = null, string? Light = null, string? Navigation = null,
    string? View = null, bool? Bloom = null, string Shading = "forward")
{
    internal static Preferences From(Args a) => new(a.Get("locale"), a.Get("light"), a.Get("navigation"),a.Get("view"),
        a.Get("bloom") switch { "on"=>true, "off"=>false, null=>null, _=>throw new ArgumentException("Expected --bloom on|off") },
        a.Get("shading") switch { "deferred"=>"deferred", "forward" or null=>"forward",
            _=>throw new ArgumentException("Expected --shading forward|deferred") });
}

internal sealed record Card(int Schema, string Locale, string Light, string Navigation, string Accent,
    int ActionHeight, int ActionGap, int ActionSize, string Primary, string Waiting, string[] Actions, string[] Focus, bool Bloom = false,
    ResourceReference? Panel = null);

internal sealed class StudioDesign
{
    static readonly JsonSerializerOptions Strict = new(Wire.Json)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false
    };
    public Card Card { get; }
    public UI.UiTemplate? Panel { get; }
    public int Accent { get; }
    public string Locale { get; }
    public string Navigation { get; }
    public string Light { get; }
    public float[] Lighting { get; }
    public Reflector[] Reflectors { get; } = [];
    sealed record Coating([property:JsonRequired] uint Id, [property:JsonRequired] float Reflectance,
        float Roughness=0, float Range=0);
    public string[] Lights { get; }
    public GameContent Content { get; }
    public Preferences Overrides { get; private set; }
    public bool Custom { get; }
    readonly Dictionary<string, Dictionary<string, string>> translations = [];
    public string Text(string key) => Content.Text(key);
    internal static readonly string[] Views = ["color","normals","depth","ao","light"];
    internal byte[] Grade { get; }
    internal int Mode { get; private set; }
    public bool Bloom => Mode==0 && (Overrides.Bloom ?? Card.Bloom);
    public object Report => new { Locale, Light, Navigation, Lights, Card.Focus, Card.Actions, Card.Accent, view=Views[Mode],
        Overrides.Shading, Bloom, gradeBytes=Grade.Length };
    static int ReadMode(string? view)
    {
        int mode=Array.IndexOf(Views,view??"color");
        return mode>=0 ? mode : throw new InvalidDataException("Expected --view color|normals|depth|ao|light");
    }

    // Keep the loaded content, shader and theme pinned to this session. A capture
    // must not reload the project on disk or change the next interactive frame.
    internal StudioDesign ForCapture(Args args)
    {
        if (!args.Has("view") && !args.Has("shading") && !args.Has("bloom")) return this;
        var request=Preferences.From(args);
        var result=(StudioDesign)MemberwiseClone();
        result.Overrides=Overrides with
        {
            View=request.View ?? Overrides.View,
            Shading=args.Has("shading") ? request.Shading : Overrides.Shading,
            Bloom=request.Bloom ?? Overrides.Bloom
        };
        result.Mode=ReadMode(result.Overrides.View);
        return result;
    }

    public StudioDesign(string root, Preferences prefs)
    {
        Overrides = prefs;
        Mode=ReadMode(prefs.View);
        string shader=Path.Combine(root,"shaders","grade.wgsl");
        Grade=File.Exists(shader)?File.ReadAllBytes(shader):[];
        if(Grade.Length>8192 || (File.Exists(shader) && Grade.Length==0)) throw new InvalidDataException("grade.wgsl must be 1..8192 bytes");
        Custom = File.Exists(Path.Combine(root, "ui", "order.json"));
        T Read<T>(string relative)
        {
            string path = Path.Combine(root, relative);
            try
            {
                using Stream stream = File.Exists(path) ? File.OpenRead(path)
                    : !Custom ? typeof(StudioDesign).Assembly.GetManifestResourceStream("Forge.Default." + Path.GetFileName(path))
                         ?? throw new FileNotFoundException(relative)
                    : throw new FileNotFoundException(relative);
                return JsonSerializer.Deserialize<T>(stream, Strict) ?? throw new InvalidDataException(relative);
            }
            catch (JsonException e) { throw new InvalidDataException(relative + " " + e.Message, e); }
        }
        Card = Read<Card>("ui/order.json");
        if (Card.Schema != 1 || Card.Actions is not { Length: >= 1 and <= 5 }
            || Card.Actions.Any(string.IsNullOrWhiteSpace) || Card.Actions.Distinct().Count() != Card.Actions.Length
            || !Card.Actions.Contains(Card.Primary) || !Card.Actions.Contains(Card.Waiting))
            throw new InvalidDataException("ui/order.json invalid action bindings");
        if (Card.Focus == null || !Card.Focus.Order().SequenceEqual(Card.Actions.Order()))
            throw new InvalidDataException("ui/order.json focus must visit each action once");
        if (Card.ActionSize is < 12 or > 22 || Card.ActionGap is < 2 or > 24 || Card.ActionHeight is < 30 or > 76
            || Card.Actions.Length * (Card.ActionHeight + Card.ActionGap) - Card.ActionGap > 179)
            throw new InvalidDataException("ui/order.json action stack overflows the order card");
        if (Card.Accent is not { Length: 7 } || Card.Accent[0] != '#' ||
            !int.TryParse(Card.Accent[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int color))
            throw new InvalidDataException("ui/order.json invalid accent color");
        Accent = color;
        foreach (var locale in new[] { "ru", "en" })
        {
            var labels = Read<Dictionary<string, string>>($"localization/{locale}.json");
            if (labels.Values.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException($"{locale}: empty translation");
            translations.Add(locale, labels);
        }
        // Every key the host renders must exist in both locales.
        {
            string[] keys = ["branch", "add", "paused", "running", "reset", "restart", "task", "selected", "obstacle", "target", "object", "camera", "play", "pause", "step", "history", "timeline", "live", "snapshot", "newBranch", "controls", "route", "compare", "reload", "reloaded", "rollback", "review", "comparison", "noBranch", "sound", "focus", "visited", "delivered", "busy", "occupied", "tip.cargo"];
            foreach (string k in keys.Concat(translations.Values.SelectMany(t => t.Keys)).Distinct())
                foreach (var (locale, items) in translations)
                    if (!items.ContainsKey(k)) throw new InvalidDataException($"localization/{locale}.json missing {k}");
        }
        Locale = prefs.Locale ?? Card.Locale;
        Navigation = prefs.Navigation ?? Card.Navigation;
        if (!translations.ContainsKey(Locale) || !translations.ContainsKey(Card.Locale)) throw new InvalidDataException("Expected ru or en");
        if (Navigation is not ("bfs" or "astar") || Card.Navigation is not ("bfs" or "astar")) throw new InvalidDataException("Expected bfs or astar");
        const string coatings="materials/reflections.json";
        if(File.Exists(Path.Combine(root,coatings)))
        {
            var items=Read<Coating[]>(coatings);
            var ids=new HashSet<uint>();
            if(items.Length>64 || items.Any(m=>m==null || !ids.Add(m.Id) ||
                !(m.Reflectance>0 && m.Reflectance<=1 && m.Roughness>=0 && m.Roughness<=1 && m.Range>=0 && m.Range<=1e12f)))
                throw new InvalidDataException(coatings+" requires up to 64 unique IDs, reflectance in (0,1], roughness in [0,1] and range in [0,1e12]");
            Reflectors=items.Select(m=>new Reflector(m.Id,m.Reflectance,m.Roughness,m.Range)).ToArray();
        }
        var lights = Read<Dictionary<string, float[]>>("materials/lighting.json");
        foreach (var (name, values) in lights)
            if (Check.Id(name) != name || values is not { Length: 8 } || values.Any(v => !float.IsFinite(v) || v < 0 || v > 16) ||
                !translations["ru"].ContainsKey(name))
                throw new InvalidDataException($"materials/lighting.json invalid preset {name}");
        Lights = lights.Keys.ToArray();
        Light = prefs.Light ?? Card.Light;
        if (!lights.ContainsKey(Card.Light) || !lights.TryGetValue(Light, out var lighting)) throw new InvalidDataException("Unknown light preset " + Light);
        Lighting = lighting;
        Content = new(root, Navigation, Locale, translations[Locale]);
        if (Custom && Card.Panel != null)
        {
            foreach (var (locale,items) in translations)
                if (!items.ContainsKey("pad")) throw new InvalidDataException($"localization/{locale}.json missing pad");
            Panel = Content.Document<UI.UiTemplate>(Card.Panel);
        }
    }
    public void Validate(IGame game)
    {
        if (game.Flat && Overrides.Shading == "deferred")
            throw new InvalidDataException("Deferred lighting requires a 3D project");
        if (!Custom) return;
        foreach (var id in Card.Actions)
            if (game.Actions.Count(a => a.Id == id && !a.TakesCell && !a.TakesPath) != 1)
                throw new InvalidDataException($"ui/order.json {id}: expected one keyboard action");
#if WINDOWS
        // Use the same typeface and bounds as the interactive card. No GPU is opened.
        using var bitmap = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bitmap);
        using var format = new StringFormat(StringFormat.GenericDefault) { FormatFlags = StringFormatFlags.NoWrap };
        foreach (var (locale, d) in translations)
        {
            void Fit(string key, int pixels, int width, int height, bool bold, string suffix = "")
            {
                using var font = new Font("Segoe UI", pixels, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
                format.FormatFlags = height > pixels * 2 ? 0 : StringFormatFlags.NoWrap;
                var text = d[key] + suffix;
                var bounds = g.MeasureString(text, font, new SizeF(width, 10000), format, out int chars, out _);
                if (chars < text.Length || bounds.Width > width + .1f || bounds.Height > height + .1f)
                    throw new InvalidDataException($"localization/{locale}.json {key} text overflow ({width}x{height})");
            }
            if (Panel != null)
            {
                try { OrderPanel.Validate(this,game,d); }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException($"localization/{locale}.json {ex.Message}",ex);
                }
                continue;
            }
            foreach (var id in Card.Actions)
                Fit(id, Card.ActionSize, 278, Card.ActionHeight, true, "    " + game.Actions.Single(a => a.Id == id).Key);
            Fit("goal", 21, 292, 60, true);
            foreach (string key in d.Keys.Where(k => k.StartsWith("tip."))) Fit(key, 16, 292, 66, false);
            foreach (string key in new[] { "actor", "cargo", "pickup", "desk", "rack", "floor", "scenery" }.Where(d.ContainsKey)) Fit(key, 24, 270, 36, true);
            foreach (string key in new[] { "idle", "blocked", "carrying", "collect", "delivered" }.Where(d.ContainsKey)) Fit(key, 17, 270, 30, true);
        }
#endif
    }
}
