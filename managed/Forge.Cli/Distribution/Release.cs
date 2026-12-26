#if !PLAYER
using System.Security.Cryptography;
using System.Text;

namespace Forge;

internal static partial class Delivery
{
    sealed record Prepared(string Package, string Digest);
    const string Index = "release.json";

    static string KeyId(ECDsa key) => Wire.Digest(key.ExportSubjectPublicKeyInfo());

    static object Keygen(string output)
    {
        Require(!Path.Exists(output), "Key directory must be new");
        for (var dir = Directory.GetParent(output); dir != null; dir = dir.Parent)
            Require(!File.Exists(Path.Combine(dir.FullName, "game.toml")) &&
                    !dir.Name.Equals(".forge", StringComparison.OrdinalIgnoreCase),
                    "Generate the signing key outside any game project");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(output);
        else Directory.CreateDirectory(output, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        NoLink(output);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string secret = Path.Combine(output, "signing.pem"), trust = Path.Combine(output, "verify.pem");
        using (var stream = new FileStream(secret, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(secret, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            stream.Write(Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()));
        }
        using (var stream = new FileStream(trust, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(Encoding.ASCII.GetBytes(key.ExportSubjectPublicKeyInfoPem()));
        return new { keyId = KeyId(key), publicKey = trust, privateKeyFile = secret };
    }

    static ECDsa OpenKey(string path, bool signing)
    {
        string pem = Encoding.ASCII.GetString(Read(path));
        Require(pem.StartsWith(signing ? "-----BEGIN PRIVATE KEY-----" : "-----BEGIN PUBLIC KEY-----",
                               StringComparison.Ordinal), "Expected an ECDSA private signing key or public verification key");
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            Require(key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value,
                    "Expected an ECDSA P-256 key");
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    static (Manifest Info, string Id) Verified(byte[] raw, ECDsa key, string game, string channel)
    {
        var envelope = Decode<Envelope>(raw);
        Require(key.VerifyData(envelope.Manifest, envelope.Signature, HashAlgorithmName.SHA256),
                "Release signature verification failed");
        var manifest = Decode<Manifest>(envelope.Manifest);
        Validate(manifest, game, channel);
        return (manifest, Wire.Digest(envelope.Manifest));
    }

    static object Prepare(string work, Config project, string channel, string folder)
    {
        var manifest = Inspect(folder, channel, project);
        byte[] bytes = Encode(manifest);
        Require(bytes.Length <= MaxIndex * 7 / 10, "Release index too large");
        string digest = Wire.Digest(bytes);
        Wire.Atomic(Path.Combine(work, "prepared.json"), Encode(new Prepared(folder, digest)));
        return new { prepared = true, published = false, channel, manifest.Game, manifest.Version, manifest.Contract,
                     digest, files = manifest.Files.Length, bytes = manifest.Files.Sum(f => f.Size) };
    }

    // Write only a bounded stream and only expose complete, verified objects.
    static void Transfer(Stream source, string destination, Entry file, CancellationToken token = default)
    {
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long remaining = file.Size;
                while (remaining > 0)
                {
                    int got = source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), token)
                                    .AsTask().GetAwaiter().GetResult();
                    if (got == 0) throw new EndOfStreamException($"Incomplete download: {file.Path}");
                    output.Write(buffer, 0, got);
                    remaining -= got;
                }
                Require(source.ReadAsync(buffer.AsMemory(0, 1), token).AsTask().GetAwaiter().GetResult() == 0,
                        "Oversized object: " + file.Path);
                output.Flush(true);
            }
            Require(Describe(temp, file.Path) == file, "Object checksum mismatch: " + file.Path);
            File.Move(temp, destination, true);
        }
        finally { File.Delete(temp); }
    }

    static bool Matches(string path, Entry file)
    {
        if (!File.Exists(path)) return false;
        NoLink(path);
        return new FileInfo(path).Length == file.Size && Describe(path, file.Path) == file;
    }

    static bool Within(string file, string folder) =>
        file.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    static object Publish(string work, string projectRoot, Config project, string channel, string? expected)
    {
        var ready = Decode<Prepared>(Read(Path.Combine(work, "prepared.json")));
        var m = Inspect(ready.Package, channel, project);
        byte[] payload = Encode(m);
        string digest = Wire.Digest(payload);
        Require(ready.Digest == digest && (expected == null || digest == expected),
                "Release has changed. Inspect the package and prepare again.");
        var file = Environment.GetEnvironmentVariable("FORGE_SIGNING_KEY_FILE");
        if (string.IsNullOrWhiteSpace(file)) throw new ArgumentException("Set FORGE_SIGNING_KEY_FILE outside the project");
        string keyPath = Path.GetFullPath(file);
        Require(!Within(keyPath, projectRoot) && !Within(keyPath, ready.Package),
                "Keep the signing key outside the project and player");
        using var key = OpenKey(keyPath, signing: true);
        var site = Subdir(work, "site");
        string index = Path.Combine(site, Index);
        if (File.Exists(index))
        {
            var previous = Verified(Read(index), key, m.Game, channel);
            Require(Number(m.Version) > Number(previous.Info.Version) || digest == previous.Id,
                    "Refusing to replace or downgrade a published version");
        }
        var signed = Encode(new Envelope(payload, key.SignData(payload, HashAlgorithmName.SHA256)));
        Require(signed.Length <= MaxIndex && Verified(signed, key, m.Game, channel).Id == digest,
                "Invalid signed release");
        string objects = Subdir(site, "objects");
        int added = 0;
        long bytes = 0;
        foreach (var item in m.Files.DistinctBy(f => f.Sha256))
        {
            string target = Path.Combine(objects, item.Sha256);
            if (Matches(target, item)) continue;
            using var source = File.OpenRead(Path.Combine(ready.Package, item.Path));
            Transfer(source, target, item);
            added++;
            bytes += item.Size;
        }
        // The channel pointer is the only mutable object in a healthy feed.
        Wire.Atomic(index, signed);
        return new { published = true, destination = "local-directory", uploaded = false, site, channel,
                     m.Game, m.Version, m.Contract, digest, keyId = KeyId(key), files = m.Files.Length,
                     addedObjects = added, addedBytes = bytes };
    }
}
#endif
