#if !PLAYER
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace Forge;

internal static partial class Delivery
{
    // One installation has one pinned publisher, project and channel.
    sealed record Identity(string Schema, string Game, string Channel, string KeyId);

    sealed class Site : IDisposable
    {
        readonly Uri root;
        readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        public Site(string url)
        {
            root = new Uri(url.TrimEnd('/') + "/", UriKind.Absolute);
            bool local = IPAddress.TryParse(root.IdnHost, out var addr) && IPAddress.IsLoopback(addr);
            Require((root.Scheme == "https" || (root.Scheme == "http" && local)) &&
                    root.Query == "" && root.UserInfo == "" && root.Fragment == "",
                    "Expected an HTTPS site or loopback HTTP address without credentials, query or fragment");
        }

        public void Dispose() => client.Dispose();

        HttpResponseMessage Get(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, path));
            var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            response.Dispose();
            throw new HttpRequestException($"Release server returned HTTP {(int)response.StatusCode}");
        }

        public byte[] IndexBytes()
        {
            using var response = Get(Index);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            response.Content.LoadIntoBufferAsync(MaxIndex, timeout.Token).GetAwaiter().GetResult();
            return response.Content.ReadAsByteArrayAsync(timeout.Token).GetAwaiter().GetResult();
        }

        public void Download(string destination, Entry file)
        {
            using var response = Get("objects/" + file.Sha256);
            Require(response.Content.Headers.ContentLength is not long length || length == file.Size,
                    "Unexpected download length: " + file.Path);
            using var stream = response.Content.ReadAsStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            Transfer(stream, destination, file, timeout.Token);
        }
    }

    static string VersionPath(string versions, string id)
    {
        Require(Digest(id), "Invalid installation pointer");
        return Path.Combine(versions, id);
    }

    static Manifest Installed(string versions, string id, Identity app, ECDsa key, bool checkFiles)
    {
        string path = VersionPath(versions, id);
        NoLink(path);
        var verified = Verified(Read(Path.Combine(path, Index)), key, app.Game, app.Channel);
        Require(verified.Id == id, "Installed release identity mismatch");
        if (checkFiles)
        {
            var actual = Inspect(Path.Combine(path, "player"), app.Channel);
            Require(Wire.Digest(Encode(actual)) == id, "Installed player does not match signed contents");
        }
        return verified.Info;
    }

    static void Materialize(string versions, string cache, string digest, Manifest manifest, byte[] signed)
    {
        string final = VersionPath(versions, digest);
        string staging = Path.Combine(versions, ".pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var player = Subdir(staging, "player");
            foreach (var f in manifest.Files)
                File.Copy(Path.Combine(cache, f.Sha256), Destination(player, f.Path));
            var actual = Inspect(player, manifest.Channel);
            Require(Wire.Digest(Encode(actual)) == digest, "Assembled player differs from the signed release");
            Wire.Atomic(Path.Combine(staging, Index), signed);
            Directory.Move(staging, final);
        }
        finally
        {
            if (Directory.Exists(staging) && Path.GetDirectoryName(Path.GetFullPath(staging)) == versions)
            {
                NoLink(staging);
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    static object Update(Args args, string channel)
    {
        string action = args[1];
        Require(action is "install" or "status" or "rollback", "Expected update install, status or rollback");
        args.Expect(2, "channel", "key", "game", "destination", "source", "migrate-saves");
        bool migrate = args.Has("migrate-saves");
        Require(!migrate || (action == "install" && args.Get("migrate-saves") == "player"),
                "Only install accepts --migrate-saves player");
        Require((action == "install") == args.Has("source"), "Only install requires --source");
        using var key = OpenKey(Path.GetFullPath(Need(args, "key")), signing: false);
        var app = new Identity(Schema, Check.Id(Need(args, "game")), channel, KeyId(key));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Need(args, "destination")));
        if (action == "install") Directory.CreateDirectory(root);
        NoLink(root);
        string identity = Path.Combine(root, "identity.json");
        string pointer = Path.Combine(root, "current.json");
        if (action != "install") Require(File.Exists(identity), "No installation at this destination");
        if (!File.Exists(identity)) Require(!Directory.EnumerateFileSystemEntries(root)
            .Any(p => Path.GetFileName(p) != "writer.lock"), "Expected an empty installation directory");
        using var gate = Lock(root);
        bool fresh = !File.Exists(identity);
        if (fresh) Require(Directory.EnumerateFileSystemEntries(root).All(p => Path.GetFileName(p) == "writer.lock"),
                           "Expected an empty installation directory");
        else Require(Decode<Identity>(Read(identity)) == app, "Installation identity mismatch");
        var state = File.Exists(pointer) ? Decode<InstallationState>(Read(pointer)) : null;
        string versions = Path.Combine(root, "versions");
        if (Directory.Exists(versions)) NoLink(versions);
        long downloaded = 0;
        int fetched = 0;
        Manifest active;
        if (action == "install")
        {
            using var site = new Site(Need(args, "source"));
            var raw = site.IndexBytes();
            var (info, id) = Verified(raw, key, app.Game, app.Channel);
            if (fresh) Wire.Atomic(identity, Encode(app));
            Subdir(root, "versions");
            if (state != null)
            {
                var highest = Installed(versions, state.Highest, app, key, false);
                Require(id == state.Highest || Number(info.Version) > Number(highest.Version),
                        "Refusing an older or conflicting release");
            }
            if (!Directory.Exists(VersionPath(versions, id)))
            {
                var cache = Subdir(root, "objects");
                foreach (var f in info.Files.DistinctBy(f => f.Sha256))
                {
                    string path = Path.Combine(cache, f.Sha256);
                    if (Matches(path, f)) continue;
                    site.Download(path, f);
                    downloaded += f.Size;
                    fetched++;
                }
                Materialize(versions, cache, id, info, raw);
            }
            active = Installed(versions, id, app, key, true);
            if (state?.Current != id)
            {
                state = Activate(root, versions, state, id, app, key, migrate);
                Wire.Atomic(pointer, Encode(state));
            }
        }
        else
        {
            if (state == null) throw new InvalidOperationException("No installed player");
            if (action == "rollback")
            {
                var prior = state.Previous ?? throw new InvalidOperationException("No previous installation");
                active = Installed(versions, prior, app, key, true);
                Require(SessionHash(root, state.Backup) == state.BackupHash, "Damaged backup session");
                state = new(prior, null, state.Highest, state.Backup);
                Wire.Atomic(pointer, Encode(state));
            }
            else active = Installed(versions, state.Current, app, key, true);
        }
        string exe = Path.Combine(VersionPath(versions, state.Current), "player", "ForgePlayer.exe");
        string? session = state.Profile == null ? null : InstalledProfile.SessionFile(root, state.Profile);
        return new { action, verified = true, app.Game, app.Channel, app.KeyId, active.Version, active.Contract,
                     digest = state.Current, previous = state.Previous, exe, session, hasSession = File.Exists(session), files = active.Files.Length,
                     installedBytes = active.Files.Sum(f => f.Size), downloadedBytes = downloaded, fetchedObjects = fetched };
    }
}
#endif
