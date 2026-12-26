using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge;

// An explicit, inspectable local artifact. No user names, request IDs, directory
// names, raw game snapshots, free text, client keys or network operations.
internal static partial class Diagnostics
{
    sealed record Event(long Issued, long At, string Action, int X, int Z,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Via = null)
    {
        public Input ToInput()
        {
            if (Via is null) return new Input(Action, X, Z);
            if (X != 0 || Z != 0) throw new InvalidDataException("A route cannot take a separate cell");
            return GridRoute.Create(Action, GridRoute.Read(Via.Value));
        }
    }
    sealed record Packet(int Schema, string Project, string Contract, int Hz, string Navigation, long Tick, string Hash, Event[]? Inputs);
    static readonly JsonSerializerOptions Strict = new(Wire.Json)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false
    };

    static readonly JsonSerializerOptions CrashFormat = new(Strict)
        { RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true };

    static Event RecordedEvent(Session session, Input cmd, long issued, long at)
    {
        if (cmd.Data.HasValue)
        {
            if (!session.Game.Actions.Any(a => a.Id == cmd.Action && a.TakesPath))
                throw new InvalidDataException("Custom payloads cannot be included");
            // Export only canonical integer pairs, never arbitrary game data.
            cmd = GridRoute.Create(cmd.Action, GridRoute.Read(cmd));
        }
        return new Event(issued, at, Check.Id(cmd.Action), cmd.X, cmd.Z, cmd.Data);
    }

    static Event[] Journal(Session session, int limit = int.MaxValue)
    {
        var log = session.Dump().GetProperty("tracks").GetProperty(session.Branch).GetProperty("log");
        if (log.GetArrayLength() > limit) throw new InvalidDataException("Too many journal entries");
        return log.EnumerateArray().Select(e => RecordedEvent(session,
            e.GetProperty("input").Deserialize<Input>(Wire.Json)!,
            e.GetProperty("issued").GetInt64(), e.GetProperty("at").GetInt64())).ToArray();
    }

#if !PLAYER
    internal static object Handle(Project project, Session session, string state, Args a)
    {
        if (a[1] == "replay") return Replay(project, a[2]);
        if (a[1] == "verify") return Verify(project,a[2]);
        if (a[1] is not ("preview" or "save" or "review" or "export"))
            throw new ArgumentException("Expected preview, save, replay, review, export or verify");
        var inputs = a.Has("inputs") ? Journal(session) : null;
        var packet = new Packet(1, project.Id, project.Contract, project.Hz, project.Design.Navigation, session.Game.Tick, session.Game.Hash(), inputs);
        if (a[1] is "review" or "export") return Review(project,state,packet,a);
        if (a[1] == "preview") return new { packet, saved = false, sent = false };
        string file = Path.Combine(state, "reports", Guid.NewGuid().ToString("N") + ".json");
        var data = JsonSerializer.SerializeToUtf8Bytes(packet, Strict);
        Wire.Atomic(file, data);
        return new { file, bytes = data.Length, hasInputs = inputs != null, saved = true, sent = false };
    }
    static object Replay(Project project, string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("Diagnostic packet exceeds 8 MiB");
        var packet = JsonSerializer.Deserialize<Packet>(stream, Strict) ?? throw new InvalidDataException("Empty packet");
        var hash=Reproduce(project,packet);
        if (hash != packet.Hash) throw new InvalidDataException($"Playback mismatch at recorded tick {packet.Tick}");
        return new { matches = true, hash, tick = packet.Tick, inputs = packet.Inputs!.Length, sent = false };
    }

    static string Reproduce(Project project, Packet packet)
    {
        if (packet.Schema != 1 || project.Id != packet.Project || project.Contract != packet.Contract || packet.Hz != project.Hz)
            throw new InvalidDataException("Expected matching project, runtime and content revision");
        if (packet.Inputs == null) throw new InvalidDataException("Input journal was not included");
        if (packet.Navigation != project.Design.Navigation) throw new InvalidDataException("Select the recorded navigation algorithm");
        using var test = new Session(project.Create, project.Contract, "repro", project.Hz, project.Seed);
        foreach (var cmd in packet.Inputs)
        {
            if (cmd.Issued < test.Game.Tick || cmd.Issued > packet.Tick || cmd.At < cmd.Issued ||
                !test.Game.Actions.Any(a => a.Id == cmd.Action && a.TakesPath == cmd.Via.HasValue &&
                    (a.TakesCell || cmd.X == 0 && cmd.Z == 0)))
                throw new InvalidDataException("Invalid input time or action");
            test.Advance(cmd.Issued - test.Game.Tick);
            test.Submit(cmd.ToInput(), at: cmd.At);
        }
        test.Advance(packet.Tick - test.Game.Tick);
        return test.Game.Hash();
    }
#endif
}
