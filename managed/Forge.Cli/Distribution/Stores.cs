#if !PLAYER
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge;

internal static partial class Delivery
{
    sealed record StoreConfig(int Schema, string Game, Dictionary<string, StoreChannel> Channels);
    sealed record StoreChannel(SteamDepot? Steam = null, ItchPage? Itch = null);
    sealed record SteamDepot(uint AppId, uint DepotId);
    sealed record ItchPage(string Project, string Channel);
    sealed record StoreFiles(string Target, Dictionary<string, string> Scripts, string? Launcher);

    static bool Slug(string s) => s.Length is > 0 and <= 100 && s[0] != '-' &&
        s.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    static StoreFiles StoreSettings(string root, Config game, string channel, string store)
    {
        string path = Path.Combine(root, "publishing");
        NoLink(path);
        var settings = JsonSerializer.Deserialize<StoreConfig>(Read(Path.Combine(path, "stores.json")),
            new JsonSerializerOptions {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
                RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            });
        Require(settings is { Schema: 1 } && settings.Game == game.Id, "Wrong store schema or game");
        var selected = settings!.Channels.GetValueOrDefault(channel);
        if (store == "itch")
        {
            var page = selected?.Itch ?? throw new InvalidDataException("No itch target for this channel");
            string[] parts = page.Project.Split('/');
            Require(parts.Length == 2 && parts.All(Slug) && Slug(page.Channel), "Invalid itch project or channel");
            return new($"{page.Project}:{page.Channel}", new(),
                "[[actions]]\nname = \"launch\"\npath = \"ForgePlayer.exe\"\n");
        }
        var depot = selected?.Steam ?? throw new InvalidDataException("No Steam target for this channel");
        Require(depot.AppId > 0 && depot.DepotId > 0 && depot.AppId != depot.DepotId, "Invalid Steam IDs");
        return new($"{depot.AppId}/{depot.DepotId}", new() {
            [$"app_preview_{depot.AppId}.vdf"] = SteamScript(depot, channel, game.Version, true),
            [$"app_build_{depot.AppId}.vdf"] = SteamScript(depot, channel, game.Version, false)
        }, null);
    }

    // Only numeric IDs and the validated local channel enter VDF. No SetLive,
    // shell snippets, external content paths, passwords or arbitrary VDF fragments.
    static string SteamScript(SteamDepot depot, string channel, string version, bool preview) => $$"""
        "AppBuild"
        {
            "AppID" "{{depot.AppId}}"
            "Desc" "Forge {{channel}} {{version}}"
            "ContentRoot" "../content"
            "BuildOutput" "../output"
            "Preview" "{{(preview ? 1 : 0)}}"
            "Depots"
            {
                "{{depot.DepotId}}"
                {
                    "FileMapping"
                    {
                        "LocalPath" "*"
                        "DepotPath" "."
                        "Recursive" "1"
                    }
                }
            }
        }
        """ + "\n";

    static Entry Generated(string path, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        return new(path, bytes.Length, Wire.Digest(bytes));
    }

    static void CheckStage(string stage, Manifest manifest, StoreFiles generated)
    {
        NoLink(stage);
        var expected = manifest.Files.AsEnumerable();
        if (generated.Launcher != null) expected = expected.Append(Generated(".itch.toml", generated.Launcher));
        CheckDirectory("content", expected);
        if (generated.Scripts.Count > 0)
        {
            CheckDirectory("scripts", generated.Scripts.Select(kv => Generated(kv.Key, kv.Value)));
            NoLink(Path.Combine(stage, "output"));
        }
        void CheckDirectory(string name, IEnumerable<Entry> entries)
        {
            string folder = Path.Combine(stage, name);
            Require(Inventory(folder, folder).OrderBy(f => f.Path, StringComparer.Ordinal)
                    .SequenceEqual(entries.OrderBy(f => f.Path, StringComparer.Ordinal)),
                    "Staged " + name + " differs from the verified release");
        }
    }

    static void StagePlayer(string stage, string package, Manifest manifest, StoreFiles generated)
    {
        string temp = stage + "." + Guid.NewGuid().ToString("N") + ".part";
        Directory.CreateDirectory(temp);
        try
        {
            string content = Subdir(temp, "content");
            foreach (var file in manifest.Files)
            {
                string path = Path.Combine(package, file.Path);
                NoLink(path);
                using var input = File.OpenRead(path);
                Transfer(input, Destination(content, file.Path), file);
            }
            if (generated.Launcher != null)
                File.WriteAllText(Path.Combine(content, ".itch.toml"), generated.Launcher);
            if (generated.Scripts.Count > 0)
            {
                string scripts = Subdir(temp, "scripts");
                Subdir(temp, "output");
                foreach (var (name, value) in generated.Scripts)
                    File.WriteAllText(Path.Combine(scripts, name), value);
            }
            CheckStage(temp, manifest, generated);
            Directory.Move(temp, stage);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    static object Store(Args args, string root, Config game, string channel, string work, string store, bool prepare)
    {
        Number(game.Version);
        var generated = StoreSettings(root, game, channel, store);
        string pointer = Path.Combine(work, "prepared.json");
        var ready = prepare ? null : Decode<Prepared>(Read(pointer));
        string package = ready?.Package ?? Path.GetFullPath(Need(args, "package"));
        var manifest = Inspect(package, channel, game);
        string digest = Wire.Digest(Encode(new { store, manifest, generated }));
        Require(ready == null || ready.Digest == digest, "Store settings or source package changed. Prepare again.");
        string? expected = args.Op == "publish" ? Need(args, "expect") : args.Get("expect");
        Require(expected == null || expected == digest, "Expected store digest does not match");
        string stage = Path.Combine(work, digest);
        if (prepare && !Directory.Exists(stage)) StagePlayer(stage, package, manifest, generated);
        else CheckStage(stage, manifest, generated);
        if (prepare) Wire.Atomic(pointer, Encode(new Prepared(package, digest)));

        string content = Path.Combine(stage, "content");
        string[] scripts = generated.Scripts.Keys.Select(s => Path.Combine(stage, "scripts", s)).ToArray();
        int files = manifest.Files.Length + (generated.Launcher != null ? 1 : 0);
        long bytes = manifest.Files.Sum(f => f.Size) + Encoding.UTF8.GetByteCount(generated.Launcher ?? "");
        var receipt = args.Op == "publish" ? RunStoreTool(args, store, generated, stage, manifest, files) : null;
        return new { store, channel, generated.Target, manifest.Game, manifest.Version, manifest.Contract,
                     digest, content, scripts, files, bytes, verified = true, receipt };
    }
}
#endif
