using System.Text.Json;

namespace Forge;

// Only the installed game is ever loaded. A source is a contract in this game's
// profile, never an executable or a user-supplied path. The original stays playable.
internal sealed class GameProfile : IDisposable
{
    readonly FileStream writer;
    internal string DirectoryPath { get; }
    internal string Recording => Path.Combine(DirectoryPath, "session.json");
    string Receipt => Path.Combine(DirectoryPath, "transfer.json");

    static void CheckPath(string path)
    {
        if (new FileInfo(path).LinkTarget != null)
            throw new InvalidDataException("Profile links are not supported");
    }

    internal GameProfile(string id, string contract, bool existing = false)
    {
        if (contract.Length != 64 || !contract.All(char.IsAsciiHexDigitUpper))
            throw new ArgumentException("Expected a complete source contract from --prepare-save");
        string? data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(data) || !Path.IsPathFullyQualified(data))
            data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create);
        if (!Path.IsPathFullyQualified(data)) throw new IOException("Missing local profile directory");
        string path = data;
        foreach (string part in new[] { "Forge", "games", Check.Id(id), contract })
        {
            path = Path.Combine(path, part);
            CheckPath(path);
            if (!existing) Directory.CreateDirectory(path);
        }
        DirectoryPath = path;
        CheckPath(Recording);
        CheckPath(Receipt);
        string gate = Path.Combine(path, "writer.lock");
        CheckPath(gate);
        writer = new FileStream(gate, existing ? FileMode.Open : FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose() => writer.Dispose();

    static string Digest(string file) => Wire.Digest(File.ReadAllBytes(file));

    static string Proof(Session session) =>
        Wire.Digest(JsonSerializer.SerializeToUtf8Bytes(ReplayProof.Create(session, verifyPoints: true), Wire.Json));

    sealed record Evidence(string Schema, string Game, string Contract, string Recording, string Proof);
    const string Schema = "forge.save-transfer.v1";

    internal object Prepare(Project project)
    {
        if (!File.Exists(Recording)) throw new InvalidOperationException("No saved game to prepare");
        string digest = Digest(Recording);
        using var session = new Session(project.Create, project.Contract, "main", project.Hz, project.Seed, Recording);
        string proof = Proof(session);
        if (Digest(Recording) != digest) throw new IOException("Recording changed during preparation");
        var evidence = new Evidence(Schema, project.Id, project.Contract, digest, proof);
        Wire.Atomic(Receipt, JsonSerializer.SerializeToUtf8Bytes(evidence, Wire.Json));
        return new { prepared = true, project.Contract, session.Branch, session.Game.Tick,
                     hash = session.Game.Hash(), branches = session.List().GetArrayLength(), proof };
    }

    internal object Import(Project project, string contract)
    {
        if (contract == project.Contract) throw new ArgumentException("This build already uses that profile");
        if (File.Exists(Recording)) throw new InvalidOperationException("Destination already has a saved game");
        using var source = new GameProfile(project.Id, contract, existing: true);
        if (!File.Exists(source.Receipt)) throw new InvalidDataException("Run --prepare-save in the old game first");
        string digest = Digest(source.Recording);
        var evidence = JsonSerializer.Deserialize<Evidence>(File.ReadAllBytes(source.Receipt), Wire.Json);
        if (evidence == null || evidence.Schema != Schema || evidence.Game != project.Id ||
            evidence.Contract != contract || evidence.Recording != digest)
            throw new InvalidDataException("Stale transfer. Run --prepare-save again in the old game");

        using var session = new Session(project.Create, contract, "main", project.Hz, project.Seed, source.Recording);
        if (Proof(session) != evidence.Proof)
            throw new InvalidDataException("Branch or snapshot diverged across versions");
        string stage = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".stage");
        try
        {
            session.Rebind(project.Create, project.Contract, project.Design.Validate, stage);
            using var check = new Session(project.Create, project.Contract, "main", project.Hz, project.Seed, stage);
            if (Proof(check) != evidence.Proof || Digest(source.Recording) != digest)
                throw new InvalidDataException("Recording changed during transfer");
            var result = new { imported = true, from = contract, project.Contract, check.Branch, check.Game.Tick,
                               hash = check.Game.Hash(), branches = check.List().GetArrayLength(), evidence.Proof };
            // Same directory, never overwrite a profile created by another process.
            File.Move(stage, Recording);
            return result;
        }
        finally { File.Delete(stage); }
    }
}
