using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Forge;

public static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        IncludeFields = true
    };
    public static string Text(object o) => JsonSerializer.Serialize(o, Json);
    public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static void Atomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}

public sealed class Kernel : SafeHandleZeroOrMinusOneIsInvalid
{
    [DllImport("forge_core")] static extern uint forge_abi_version();
    [DllImport("forge_core")] static extern IntPtr forge_open();
    [DllImport("forge_core")] static extern IntPtr forge_call(Kernel handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string json);
    [DllImport("forge_core")] static extern void forge_free(IntPtr ptr);
    [DllImport("forge_core")] static extern void forge_close(IntPtr ptr);

    public static uint Abi => forge_abi_version();
    public Kernel() : base(true)
    {
        if (Abi != 1) throw new NotSupportedException("Incompatible Forge core ABI");
        SetHandle(forge_open());
    }
    protected override bool ReleaseHandle() { forge_close(handle); return true; }
    public JsonElement Call(object request)
    {
        lock (this)
        {
            var ptr = forge_call(this, Wire.Text(request));
            try
            {
                using var msg = JsonDocument.Parse(Marshal.PtrToStringUTF8(ptr)!);
                if (msg.RootElement.TryGetProperty("error", out var err))
                    throw new InvalidOperationException(err.GetString());
                return msg.RootElement.GetProperty("data").Clone();
            }
            finally { forge_free(ptr); }
        }
    }
}

/// <summary>Portable, non-secret inputs for a host to select its own installed content.</summary>
public sealed record RecordingInfo(int Hz, int Seed, JsonElement? Context);

// One session has one writer. All calls, including UI actions, run on the same thread.
public sealed class Session(Func<IGame> create, string contract, string name, int hz, int seed, string? file = null)
    : Timeline<IGame>(create, contract, name, hz, seed, file);

/// <summary>Native command log and branch history over a game-owned simulation.
/// A headless host does not need to implement scene geometry, picking or UI.</summary>
public class Timeline<T> : IDisposable where T : class, ISimulation
{
    readonly Kernel core = new();
    Func<T> create;
    string contract;
    public string Contract => contract;
    public string Name { get; }
    public string Branch { get; private set; } = "A";
    public T Game { get; private set; } = null!;
    public int Hz { get; }
    public long Revision { get; private set; }
    public int Seed { get; }
    public JsonElement? Context { get; init; }
    public bool Dirty { get; private set; }
    public string? Rejection { get; private set; }
    public Timeline(Func<T> create, string contract, string name, int hz, int seed, string? file = null)
        : this(create, contract, name, hz, seed, file != null && File.Exists(file) ? ReadFile(file) : null) { }

    // Unlike the create-or-resume constructor, Open never initializes a new world.
    // Bind only to known, local code and recompute its contract independently.
    public static Timeline<T> Open(string file, string name, Func<RecordingInfo, (Func<T> Create, string Contract)> bind)
    {
        var saved = ReadFile(file);
        if (saved.Name != name || saved.Settings is not { } settings)
            throw new InvalidDataException("Expected a matching recording with host settings");
        var binding = bind(settings);
        return new Timeline<T>(binding.Create, binding.Contract, name, settings.Hz, settings.Seed, saved);
    }

    Timeline(Func<T> create, string contract, string name, int hz, int seed, Envelope? saved)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hz);
        this.create = create; this.contract = contract; Name = name; Hz = hz; Seed = seed;
        if (saved == null)
        {
            Game = create();
            Game.Start(seed);
            core.Call(new {op="init",branch=Branch,data=Game.Save()});
            Dirty = true;
        }
        else
        {
            if (saved.Contract != contract || saved.Name != name ||
                saved.Settings is { } info && (info.Hz != hz || info.Seed != seed))
                throw new InvalidDataException("Incompatible or damaged recording. Start a new --session or restore matching game files.");
            Context = saved.Settings?.Context;
            core.Call(new {op="load",value=JsonSerializer.Deserialize<JsonElement>(saved.Data)});
            Switch(saved.Branch);
            if (Game.Hash() != saved.World) throw new InvalidDataException("Replay diverged from saved world");
            Dirty = false;
        }
    }
    record Envelope(string Contract, string Name, string Branch, string Hash, string World, string Data,
        RecordingInfo? Settings = null, string? SettingsHash = null);
    static string SettingsHash(RecordingInfo info, string hash) =>
        Wire.Digest(JsonSerializer.SerializeToUtf8Bytes(new {info, hash}, Wire.Json));
    static Envelope ReadFile(string file)
    {
        var saved = JsonSerializer.Deserialize<Envelope>(File.ReadAllBytes(file), Wire.Json)
            ?? throw new InvalidDataException("Missing session");
        if (saved.Data == null || Wire.Digest(Encoding.UTF8.GetBytes(saved.Data)) != saved.Hash ||
            (saved.Settings == null ? saved.SettingsHash != null :
                saved.Settings.Hz <= 0 || SettingsHash(saved.Settings, saved.Hash) != saved.SettingsHash))
            throw new InvalidDataException("Damaged recording or host settings");
        return saved;
    }
    public void Save(string file)
    {
        if (!Dirty) return;
        var data=Dump().GetRawText();
        var hash = Wire.Digest(Encoding.UTF8.GetBytes(data));
        var settings = new RecordingInfo(Hz, Seed, Context);
        var e = new Envelope(contract, Name, Branch, hash, Game.Hash(), data, settings, SettingsHash(settings, hash));
        Wire.Atomic(file,JsonSerializer.SerializeToUtf8Bytes(e,Wire.Json)); Dirty=false;
    }
    public JsonElement Dump()=>core.Call(new {op="dump"});
    public JsonElement List()=>core.Call(new {op="list"});
    public JsonElement Head()=>core.Call(new {op="head",branch=Branch});
    // Replace a module only after both restore paths and every saved point agree.
    // The existing timeline stays authoritative, including its pending command queue.
    public void Rebind(Func<T> factory,string version,Action<T> verify,string? file=null)
    {
        using var candidate=new Timeline<T>(factory,version,Name,Hz,Seed) { Context = Context };
        candidate.core.Call(new{op="load",value=Dump()});
        foreach (var b in List().EnumerateArray())
        {
            string id=b.GetProperty("branch").GetString()!;
            var head=id==Branch?Game:Read(id);
            candidate.Switch(id);
            if (candidate.Game.Hash()!=head.Hash() || candidate.Read(id,cold:true).Hash()!=head.Hash())
                throw new InvalidDataException($"Replay mismatch in {id} at {head.Tick}");
            foreach(var entry in b.GetProperty("points").EnumerateArray())
            {
                var name=entry.GetProperty("name").GetString()!;
                if(candidate.Read(id,point:name).Hash()!=Read(id,point:name).Hash())
                    throw new InvalidDataException($"Snapshot mismatch in {id}/{name}");
            }
        }
        candidate.Switch(Branch);
        verify(candidate.Game);
        if(candidate.Game.Hash()!=Game.Hash()||candidate.Rejection!=Rejection)
            throw new InvalidDataException("Reload changed state or pending rejection");
        if(file!=null)candidate.Save(file);
        create=factory;contract=version;Game=candidate.Game;Dirty=file==null;
    }
    public object Report()=>new {session=Name,branch=Branch,revision=Revision,tick=Game.Tick,hash=Game.Hash(),world=Game.Inspect(0),rejection=Rejection};
    public JsonElement Submit(Input input,string? key=null,long? expected=null,long? at=null)
    {
        if (at < 0) throw new ArgumentOutOfRangeException(nameof(at));
        long start = Game.Tick;
        var result=core.Call(new {op="submit",branch=Branch,input,key=key??Guid.NewGuid().ToString("N"),expected=expected??Revision,at});
        if (result.GetProperty("duplicate").GetBoolean()) return result;
        if (result.GetProperty("at").GetInt64()==Game.Tick)
        {
            byte[]? rollback = null;
            try
            {
                rollback = Game.Save();
                Game.Apply(input);
            }
            catch
            {
                UndoHead(start, appended: true);
                if (rollback != null) Game.Restore(rollback);
                throw;
            }
        }
        Revision=result.GetProperty("revision").GetInt64(); Dirty=true;
        return result;
    }
    // A native submit appends one entry, an advance only moves the clock.
    // The session has one writer. Materialize the potentially large journal
    // only on failure, then ask the kernel to validate it before replacement.
    void UndoHead(long tick, bool appended)
    {
        var state = JsonSerializer.SerializeToNode(Dump())!;
        var track = state["tracks"]![Branch]!;
        var log = track["log"]!.AsArray();
        if (log.Count != Revision - tick + (appended ? 1 : 0))
            throw new InvalidDataException("Timeline changed during command execution");
        if (appended) log.RemoveAt(log.Count - 1);
        track["tick"] = tick;
        core.Call(new { op = "load", value = state });
    }
    static string? Run(T game,JsonElement plan)
    {
        string? rejection=null;
        foreach(var cmd in plan.GetProperty("commands").EnumerateArray())
        {
            var at=cmd.GetProperty("at").GetInt64();
            if (game.Tick<at) game.Step(at);
            var input = cmd.GetProperty("input").Deserialize<Input>(Wire.Json)!;
            // A scheduled command can fail against a world that changed after issue.
            // Save at its execution tick, after any earlier input at the same tick.
            var rollback = cmd.GetProperty("issued").GetInt64() < at ? game.Save() : null;
            try { game.Apply(input); }
            catch(Exception e) when (rollback != null && e is ArgumentException or InvalidOperationException)
            {
                game.Restore(rollback);
                rejection = $"{at}: {e.Message}";
            }
        }
        long end=plan.GetProperty("tick").GetInt64();
        if (game.Tick<end) game.Step(end);
        if (game.Tick!=end) throw new InvalidDataException("Game clock diverged");
        return rejection;
    }
    public void Advance(long steps)
    {
        if (steps==0) return;
        // Keep only the last eight automatic checkpoints. Fast-forwarding years
        // must not allocate a snapshot for every skipped interval.
        if (steps<0 || steps>10_000_000_000L-Game.Tick) throw new ArgumentOutOfRangeException(nameof(steps));
        long period=Hz*10L,end=Game.Tick+steps;
        long next=Math.Max(Game.Tick/period+1,end/period-7)*period;
        for(;next<=end;next+=period)
        {
            AdvanceTo(next-Game.Tick);
            core.Call(new{op="snapshot",branch=Branch,name="_checkpoint_"+next,data=Game.Save(),rejection=Rejection,automatic=true});
        }
        if (end>Game.Tick) AdvanceTo(end-Game.Tick);
    }
    void AdvanceTo(long steps)
    {
        long start = Game.Tick;
        var plan=core.Call(new {op="advance",branch=Branch,steps});
        try { Rejection=Run(Game,plan)??Rejection; }
        catch
        {
            UndoHead(start, appended: false);
            Game = Read(Branch);
            throw;
        }
        Revision=plan.GetProperty("revision").GetInt64();Dirty=true;
    }
    public JsonElement Snapshot(string name)
    {
        var result=core.Call(new {op="snapshot",branch=Branch,name,data=Game.Save(),rejection=Rejection});Dirty=true;return result;
    }
    T Restore(JsonElement plan,out string? rejection)
    {
        var b=plan.GetProperty("base");
        var game=create();game.Restore(b.GetProperty("data").GetBytesFromBase64());
        if (game.Tick!=b.GetProperty("tick").GetInt64()) throw new InvalidDataException("Corrupt snapshot clock");
        rejection=Run(game,plan)??b.GetProperty("rejection").GetString();
        return game;
    }
    public T Read(string branch,long? tick=null,string? point=null,bool cold=false) =>
        Restore(core.Call(new {op="plan",branch,tick,point,cold}),out _);
    public void Switch(string branch)
    {
        var plan=core.Call(new {op="plan",branch});
        Game=Restore(plan,out var rejection);Rejection=rejection;
        Branch=branch;Revision=Game.Tick+plan.GetProperty("cursor").GetInt64();Dirty=true;
    }
    public void Fork(string to,long? tick=null,string? point=null)
    {
        var plan=core.Call(new {op="plan",branch=Branch,tick,point});
        var game=Restore(plan,out var rejection);
        core.Call(new {op="fork",branch=Branch,to,tick,point});
        Game=game;Rejection=rejection;Branch=to;Revision=game.Tick+plan.GetProperty("cursor").GetInt64();Dirty=true;
    }
    public void Dispose()=>core.Dispose();
}
