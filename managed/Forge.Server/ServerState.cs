using System.Text.Json;
using Depot;

namespace Forge.Server;

internal sealed class StateError(string code, Exception? inner = null) : Exception(code, inner);

/// <summary>One writer owns the path from validation through the last acknowledgement.</summary>
internal sealed class ServerState : IDisposable
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private readonly string? _path;
    private readonly FileStream? _writer;
    public bool Durable => _path != null;
    public Session Game { get; }
    public const int MaxCommands = 4096;

    public ServerState(string? path)
    {
        _path = path is null ? null : Path.GetFullPath(path);
        if (_path != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            // Lock a stable sidecar. The state file itself is replaced on every commit.
            try { _writer = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) { throw new StateError("state_locked", e); }
        }
        try { Game = Open(_path); }
        catch
        {
            _writer?.Dispose();
            throw;
        }
    }

    private static Session Open(string? path)
    {
        string version = $"forge-server/0.3.0/depot-1/abi-{Kernel.Abi}/hz-{World.TicksPerSecond}/seed-{Protocol.Seed}";
        Session? session = null;
        try
        {
            if (path != null)
            {
                if (Directory.Exists(path)) throw new StateError("invalid_state");
                if (File.Exists(path))
                {
                    using var file = File.OpenRead(path);
                    if (file.Length is <= 0 or > MaxBytes) throw new StateError("invalid_state");
                    using var envelope = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false });
                    if (envelope.RootElement.GetProperty("contract").GetString() != version)
                        throw new StateError("incompatible_state");
                }
            }
            session = new Session(() => new Warehouse(), version, "depot", World.TicksPerSecond, Protocol.Seed, path);
            if (!session.Dirty)
            {
                var tracks = session.Dump().GetProperty("tracks");
                if (session.Branch != "A" || tracks.EnumerateObject().Count() != 1
                    || tracks.GetProperty("A").GetProperty("log").GetArrayLength() > MaxCommands
                    || session.Read("A", point: "origin").Hash() != World.Create(Protocol.Seed).Hash()
                    || session.Read("A", cold: true).Hash() != session.Game.Hash())
                    throw new StateError("invalid_state");
            }
            return session;
        }
        catch (Exception e)
        {
            session?.Dispose();
            if (e is StateError) throw;
            throw new StateError("invalid_state", e);
        }
    }

    // Session.Save flushes a sibling temporary file and atomically replaces the old file.
    // Never acknowledge a failed write or let another client see a non-durable change.
    public void Commit()
    {
        if (_path is null || !Game.Dirty) return;
        try { Game.Save(_path); }
        catch (Exception e) { throw new StateError("state_write_failed", e); }
    }

    public void Dispose()
    {
        Game.Dispose();
        _writer?.Dispose();
    }
}
