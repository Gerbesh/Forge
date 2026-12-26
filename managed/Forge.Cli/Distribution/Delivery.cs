#if !PLAYER
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Forge;

// Only the two local command-line hosts expose delivery. Never dispatch it through
// the game session, a live bridge, a mod, a player build or an MCP tool call.
internal static partial class Delivery
{
    internal static readonly string[] Help = [
        "release keygen --output NEW_DIRECTORY",
        "release prepare --channel NAME --package PLAYER_DIRECTORY [--project PATH]",
        "publish --channel NAME [--project PATH] [--expect DIGEST] (local website directory)",
        "release prepare --store steam|itch --channel NAME --package PLAYER_DIRECTORY [--project PATH]",
        "release verify --store steam|itch --channel NAME [--expect DIGEST] [--project PATH]",
        "publish --store steam|itch --channel NAME --tool ABSOLUTE_PATH --expect DIGEST --mode preview|upload [--confirm TARGET] [--project PATH]",
        "update install --source URL --key PUBLIC_PEM --destination PATH --game ID --channel NAME [--migrate-saves player]",
        "update status | rollback --key PUBLIC_PEM --destination PATH --game ID --channel NAME"
    ];

    const string Schema = "forge.windows-x64.v1";
    const int MaxIndex = 16 * 1024 * 1024;
    sealed record Entry(string Path, long Size, string Sha256);
    sealed record Manifest(string Schema, string Game, string Channel, string Version, string Contract, Entry[] Files);
    sealed record Envelope(byte[] Manifest, byte[] Signature);

    internal static bool Handles(string command) => command is "release" or "publish" or "update";

    static string Need(Args args, string name) =>
        args.Get(name) is string s && !string.IsNullOrWhiteSpace(s) ? s :
            throw new ArgumentException($"Missing --{name}");

    internal static object Execute(Args args)
    {
        if (args.Op == "release" && args[1] == "keygen")
        {
            args.Expect(2, "output");
            return Keygen(Path.GetFullPath(Need(args, "output")));
        }
        string channel = Check.Id(Need(args, "channel"), 48);
        Component(channel);
        if (args.Op == "update") return Update(args, channel);
        bool prepare = args.Op == "release" && args[1] == "prepare";
        string? store = args.Get("store");
        if (store == null)
        {
            Require(prepare || args.Op == "publish", "Expected release prepare, release keygen or publish");
            args.Expect(prepare ? 2 : 1, "project", "channel", prepare ? "package" : "expect");
        }
        else
        {
            Require(store is "steam" or "itch", "Unknown store");
            if (args.Op == "publish")
                args.Expect(1, "project", "channel", "store", "tool", "expect", "mode", "confirm");
            else
            {
                Require(prepare || args[1] == "verify", "Expected release prepare or release verify");
                args.Expect(2, "project", "channel", "store", prepare ? "package" : "expect");
            }
        }
        string root = Path.GetFullPath(args.Get("project") ?? Directory.GetCurrentDirectory());
        var config = Game(root);
        var work = Subdir(Subdir(Subdir(root, ".forge"), "delivery"), channel);
        using var gate = Lock(work);
        if (store != null) return Store(args, root, config, channel, Subdir(work, store), store, prepare);
        return prepare ? Prepare(work, config, channel, Path.GetFullPath(Need(args, "package")))
                       : Publish(work, root, config, channel, args.Get("expect"));
    }

    static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }

    static byte[] Encode<T>(T obj) => JsonSerializer.SerializeToUtf8Bytes(obj, Wire.Json);
    static T Decode<T>(byte[] bytes) where T : class =>
        JsonSerializer.Deserialize<T>(bytes, Wire.Json) ?? throw new InvalidDataException("Empty delivery record");

    static FileStream Lock(string root)
    {
        string path = Path.Combine(root, "writer.lock");
        if (File.Exists(path)) NoLink(path);
        return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    static void NoLink(string path) =>
        Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0, "Links are not supported: " + path);

    static string Subdir(string root, string name)
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        NoLink(path);
        return path;
    }

    static byte[] Read(string path)
    {
        NoLink(path);
        using var input = File.OpenRead(path);
        Require(input.Length is > 0 and <= MaxIndex, "Invalid record size: " + path);
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    static void Component(string s)
    {
        var stem = s.Split('.')[0].ToUpperInvariant();
        Require(s.Length is > 0 and <= 240 && s[^1] is not (' ' or '.') &&
                !s.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) &&
                stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
                !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                  "0123456789¹²³".Contains(stem[3])), $"Invalid file name: {s}");
    }

    static string Destination(string folder, string path)
    {
        string[] parts = path.Split('/');
        foreach (string part in parts) Component(part);
        foreach (string part in parts[..^1]) folder = Subdir(folder, part);
        return Path.Combine(folder, parts[^1]);
    }

    static Version Number(string text)
    {
        var v = Version.Parse(text);
        Require(v.Build >= 0 && v.Revision < 0 && v.ToString() == text, "Expected numeric version X.Y.Z");
        return v;
    }

    static void Validate(Manifest m, string game, string channel)
    {
        Require(m.Schema == Schema && m.Game == game && m.Channel == channel && Digest(m.Contract),
                "Release game, channel, contract or format mismatch");
        Number(m.Version);
        Require(m.Files is { Length: > 0 and <= 50000 }, "Invalid file count");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in m.Files)
        {
            Require(file.Size is >= 0 and <= 8L * 1024 * 1024 * 1024 && Digest(file.Sha256) &&
                    file.Path.Length <= 1024 && paths.Add(file.Path), "Invalid or duplicate release entry");
            total += file.Size;
            var parts = file.Path.Split('/');
            foreach (var part in parts)
            {
                Component(part);
                Require(!part.StartsWith('.') && part is not ("code" or "templates" or "authoring"),
                        $"Private or development path: {file.Path}");
            }
            string ext = Path.GetExtension(file.Path).ToLowerInvariant();
            Require(!Diagnostics.IsLocalReport(file.Path) && ext is not (".pdb" or ".cs" or ".csproj" or ".cmd" or ".ps1" or ".bat" or ".pem" or ".key")
                    && (parts.Length == 1
                        ? ext == ".dll" && !file.Path.Equals("forge.dll", StringComparison.OrdinalIgnoreCase)
                          || file.Path is "ForgePlayer.exe" or "createdump.exe" or "game.toml" or "build.json"
                              or "ForgePlayer.deps.json" or "ForgePlayer.runtimeconfig.json"
                        : ext != ".exe" && (Project.ContentFolders.Contains(parts[0]) ||
                            parts[0] is "notices" or "en" or "ru" or "runtimes")),
                    $"Unexpected player file: {file.Path}");
        }
        Require(total <= 64L * 1024 * 1024 * 1024, "Player exceeds the current 64 GiB limit");
        foreach (string path in new[] { "build.json", "game.toml", "ForgePlayer.exe", "ForgePlayer.dll",
                 "ForgePlayer.deps.json", "ForgePlayer.runtimeconfig.json", "notices/components.json",
                 "Game.dll", "coreclr.dll", "Forge.SDK.dll", "forge_core.dll", "forge_renderer.dll", "forge_modules.dll" })
            Require(paths.Contains(path), "Missing player file: " + path);
    }

    static Entry Describe(string path, string relative)
    {
        using var file = File.OpenRead(path);
        return new(relative, file.Length, Convert.ToHexString(SHA256.HashData(file)));
    }

    static IEnumerable<Entry> Inventory(string root, string folder)
    {
        NoLink(folder);
        foreach (var path in Directory.EnumerateFileSystemEntries(folder))
        {
            NoLink(path);
            Component(Path.GetFileName(path));
            if (Directory.Exists(path))
            {
                foreach (var child in Inventory(root, path)) yield return child;
            }
            else yield return Describe(path, Path.GetRelativePath(root, path).Replace('\\', '/'));
        }
    }

    sealed record Config(string Id, string Version, string Text);
    static Config Game(string root)
    {
        string text = File.ReadAllText(Path.Combine(root, "game.toml"));
        using var kernel = new Kernel();
        var data = kernel.Call(new {op = "manifest", source = text});
        return new(data.GetProperty("id").GetString()!, data.GetProperty("version").GetString()!, text);
    }

    // Hash the Windows package exactly as Project.Contract does, even on a Unix host.
    // Never load the game's assemblies during inspection or installation.
    static Manifest Inspect(string folder, string channel, Config? project = null)
    {
        var files = Inventory(folder, folder).OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
        using var doc = JsonDocument.Parse(Read(Path.Combine(folder, "build.json")));
        var meta = doc.RootElement;
        var config = Game(folder);
        Require((project == null || config == project) && !meta.GetProperty("development").GetBoolean()
            && meta.GetProperty("project").GetString() == config.Id && meta.GetProperty("exe").GetString() == "ForgePlayer.exe"
            && meta.GetProperty("files").GetInt32() == files.Length, "Expected a matching complete release player");
        Manifest m = new(Schema, config.Id, channel, config.Version, meta.GetProperty("contract").GetString()!, files);
        Validate(m, m.Game, channel);
        foreach (var name in new[] { "ForgePlayer.exe", "coreclr.dll", "forge_core.dll", "forge_renderer.dll", "forge_modules.dll" })
        {
            using var stream = File.OpenRead(Path.Combine(folder, name));
            using var pe = new PEReader(stream);
            Require(pe.PEHeaders.CoffHeader.Machine == Machine.Amd64 && pe.PEHeaders.PEHeader != null,
                    "Expected Windows x64 module: " + name);
        }
        var notices = Project.ReadNotices(folder, "ForgePlayer.exe");
        Require(Wire.Digest(notices["components.json"]) == meta.GetProperty("noticesSha256").GetString(),
                "Notice inventory does not match the player");
        var byName = files.ToDictionary(f => f.Path);
        var text = new StringBuilder(config.Text);
        foreach (var name in new[] { "Game.dll", "Forge.SDK.dll", "forge_core.dll", "forge_renderer.dll", "forge_modules.dll" })
            text.Append(byName[name].Sha256);
        foreach (string area in Project.ContentFolders)
            foreach (var f in files.Where(f => f.Path.StartsWith(area + "/", StringComparison.Ordinal))
                                   .OrderBy(f => f.Path.Replace('/', '\\'), StringComparer.Ordinal))
                text.Append(f.Path.Replace('/', '\\')).Append(f.Sha256);
        Require(Wire.Digest(Encoding.UTF8.GetBytes(text.ToString())) == m.Contract, "Player contract mismatch");
        return m;
    }
}
#endif
