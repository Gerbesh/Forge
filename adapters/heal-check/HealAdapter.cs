using System.Text.Json;
using Forge;
using HealIt.Content;
using HealIt.Simulation;

// Headless integration probe. No client, player profile, slots or graphical resources.
internal sealed class HealAdapter : IGame
{
    public const int Hz = GameClock.SecondsPerRealSecond / ClinicSimulation.TickSeconds;
    public static string Contract { get; } = string.Join("/", "heal-check-v1", Kernel.Abi,
        ClinicSimulation.SaveSchema, typeof(ClinicSimulation).Assembly.ManifestModule.ModuleVersionId,
        typeof(HealIt.Domain.ClinicGrid).Assembly.ManifestModule.ModuleVersionId,
        typeof(ContentRegistry).Assembly.ManifestModule.ModuleVersionId,
        ClinicSimulation.ComputeBuiltInContentHash());

    private ClinicSimulation _sim = null!;
    private long _origin;
    public long Tick => (_sim.Now - _origin) / ClinicSimulation.TickSeconds;
    public string Hash() => _sim.ComputeWorldHash();
    public void Start(int seed)
    {
        _sim = new ClinicSimulation(checked((ulong)seed), workerCount: 2);
        _origin = _sim.Now;
    }

    public void Step(long tick)
    {
        if (tick < Tick) throw new ArgumentOutOfRangeException(nameof(tick));
        while (Tick < tick)
        {
            long before = _sim.Now;
            if (_sim.AdvanceWall(1_000_000L / Hz) != ClockError.None || _sim.Now - before != ClinicSimulation.TickSeconds)
                throw new InvalidOperationException("Unexpected simulation clock.");
        }
    }

    public void Apply(Input input)
    {
        bool open = input.Action switch
        {
            "open" => true, "close" => false, _ => throw new ArgumentException("Expected open or close.")
        };
        if (_sim.ReceptionOpen == open) throw new InvalidOperationException("Reception state unchanged.");
        var command = CommandEnvelope.Create(_sim.NextCommandId, CommandActor.LocalPlayer,
            _sim.WorldRevision, _sim.Now, ClinicCommand.SetReceptionOpen, new ReceptionPayload(open));
        var receipt = _sim.Submit(command);
        if (!receipt.Accepted) throw new InvalidOperationException($"Reception command failed: {receipt.Failure?.Code}.");
    }

    private sealed record Image(string Contract, long Origin, string Hash, byte[] Payload);
    public byte[] Save() => JsonSerializer.SerializeToUtf8Bytes(
        new Image(Contract, _origin, Hash(), _sim.CaptureSaveImage().Snapshot.ToArray()), Wire.Json);

    public void Restore(byte[] snapshot)
    {
        var image = JsonSerializer.Deserialize<Image>(snapshot, Wire.Json);
        if (image?.Contract != Contract || image.Payload is null || image.Hash != Wire.Digest(image.Payload))
            throw new InvalidDataException("Incompatible or damaged test snapshot.");
        var next = ClinicSimulation.RestoreSnapshot(image.Payload, workerCount: 2);
        if (next.ComputeWorldHash() != image.Hash || next.RepairedOnRestore.Count != 0 || next.Speed != 1
            || image.Origin < 0 || image.Origin > next.Now || (next.Now - image.Origin) % ClinicSimulation.TickSeconds != 0)
            throw new InvalidDataException("Snapshot cannot be replayed exactly.");
        _sim = next;
        _origin = image.Origin;
    }

    public object Inspect(uint id)
    {
        if (id != 0) throw new ArgumentException("This probe exposes only the world.");
        var desk = _sim.InspectReception();
        return new
        {
            tick = Tick, _sim.Now, _sim.WorldRevision, _sim.Waiting, _sim.Inside,
            _sim.ReceptionOpen, desk.QueueCount, desk.NoRegistrar,
            receipt = _sim.SnapshotCommandHistory().Receipts.LastOrDefault()?.Result,
            holds = _sim.InspectStaffCalls().Select(call => new { call.Id, hold = call.Hold.ToString() }).ToArray()
        };
    }

    public GameInfo Info => new("Heal it simulation check", 0, 0, 0, new(default, default, 0), "Compare the reception queue.");
    public IReadOnlyList<ActionSpec> Actions => [new("close", "Close reception", ""), new("open", "Open reception", "")];
    public Vertex[] Triangles(uint selected) => throw new NotSupportedException("Headless probe.");
    public Cell? PickCell(uint id) => null;
    public Input? Place(Cell cell) => null;
    public string Label(uint id) => "Clinic";
    public string Status => _sim.ReceptionOpen ? "Open" : "Closed";
    public string Hint => "";
    public int Score => _sim.Waiting;
    public bool Active => true;
}
