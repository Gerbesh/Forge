using System.Text.Json;

namespace Forge;

// Keep the player and its writable profile behind one atomic installation pointer.
internal sealed record InstallationState(string Current, string? Previous, string Highest,
    string? Profile = null, string? Backup = null, string? BackupHash = null);

internal static class InstalledProfile
{
    internal static string DirectoryFor(string root, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Invalid profile ID");
        string profiles = Path.Combine(root, "profiles");
        string folder = Path.Combine(profiles, id);
        foreach (var path in new[] { profiles, folder })
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Invalid profile directory");
        return folder;
    }

    internal static string SessionFile(string root, string id)
    {
        string path = Path.Combine(DirectoryFor(root, id), "play.json");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid session link");
        return path;
    }

#if PLAYER
    static (string Root, string Digest)? Location()
    {
        var player = new DirectoryInfo(Project.Home);
        var version = player.Parent;
        if (player.Name != "player" || version?.Name.Length != 64 || !version.Name.All(char.IsAsciiHexDigitUpper)
            || version.Parent?.Name != "versions" || version.Parent.Parent is not { } root) return null;
        return (root.FullName, version.Name);
    }

    static InstallationState Pointer(string root) =>
        JsonSerializer.Deserialize<InstallationState>(File.ReadAllBytes(Path.Combine(root, "current.json")), Wire.Json)
        ?? throw new InvalidDataException("Missing installation state");

    internal static IDisposable? Open(out string? session)
    {
        session = null;
        if (Location() is not { } installed) return null;
        var gate = new FileStream(Path.Combine(installed.Root, "writer.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var state = Pointer(installed.Root);
            if (state.Current != installed.Digest) throw new InvalidOperationException("Run the active installation");
            if (state.Profile != null) session = SessionFile(installed.Root, state.Profile);
            return gate;
        }
        catch { gate.Dispose(); throw; }
    }

    // Only the installed game's own code is loaded. Each side receives a disposable
    // copy of the same recording and returns evidence for every branch and snapshot.
    internal static void CheckTransfer(Project project, string id, string sourceContract)
    {
        var installed = Location() ?? throw new InvalidOperationException("Expected an installed player");
        var state = Pointer(installed.Root);
        if (id == state.Profile || id == state.Backup) throw new InvalidOperationException("Expected a staging profile");
        bool old = state.Current == installed.Digest;
        if (old && sourceContract != project.Contract) throw new InvalidDataException("Wrong source contract");
        string folder = DirectoryFor(installed.Root, id);
        string file = SessionFile(installed.Root, id);
        if (!File.Exists(file)) throw new InvalidDataException("No transfer recording");
        using var session = new Session(project.Create, sourceContract, "play", project.Hz, project.Seed, file);
        var branches = new List<object>();
        foreach (var branch in session.List().EnumerateArray())
        {
            string key = branch.GetProperty("branch").GetString()!;
            var head = session.Read(key);
            if (session.Read(key, cold: true).Hash() != head.Hash()) throw new InvalidDataException("Cold replay diverged");
            var points = branch.GetProperty("points").EnumerateArray().Select(p =>
            {
                string name = p.GetProperty("name").GetString()!;
                return new { name, hash = session.Read(key, point: name).Hash() };
            }).ToArray();
            branches.Add(new { key, head.Tick, hash = head.Hash(), points });
        }
        var proof = new { session.Branch, session.Rejection, branches,
                          log = Wire.Digest(JsonSerializer.SerializeToUtf8Bytes(session.Dump(), Wire.Json)) };
        if (!old)
        {
            string migrated = Path.Combine(folder, "migrated.json");
            session.Rebind(project.Create, project.Contract, _ => { }, migrated);
            using var check = new Session(project.Create, project.Contract, "play", project.Hz, project.Seed, migrated);
            if (check.Game.Hash() != session.Game.Hash()) throw new InvalidDataException("Transferred game diverged");
        }
        Wire.Atomic(Path.Combine(folder, old ? "before.json" : "after.json"),
            JsonSerializer.SerializeToUtf8Bytes(proof, Wire.Json));
    }
#endif
}
