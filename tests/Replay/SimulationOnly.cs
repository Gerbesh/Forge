using Forge;
using System.Text.Json;

internal static partial class Program
{
    // A simulation with no geometry, UI, camera or interaction methods.
    sealed class Counter : ISimulation
    {
        public long Tick { get; private set; }
        public int Value { get; private set; }
        public void Start(int seed) => Value = seed;
        public void Step(long tick) => Tick = tick;
        public void Apply(Input input)
        {
            Value += input.X;
            if (input.Action == "reject") throw new InvalidOperationException("rejected");
        }
        public byte[] Save() => JsonSerializer.SerializeToUtf8Bytes(new long[] { Tick, Value });
        public void Restore(byte[] snapshot)
        {
            var data = JsonSerializer.Deserialize<long[]>(snapshot)!;
            Tick = data[0];
            Value = checked((int)data[1]);
        }
        public string Hash() => Wire.Digest(Save());
        public object Inspect(uint id) => new { Tick, Value };
    }

    static void SimulationOnly(string root)
    {
        string file = Path.Combine(root, "counter.json");
        try
        {
            using var live = new Timeline<Counter>(() => new(), "counter-v1", "trial", 10, 4);
            live.Submit(new("add", 2), "a", at: 5);
            live.Snapshot("pending");
            live.Advance(9);
            Check(live.Game.Value == 6 && live.Read("A", tick: 4).Value == 4, "Simulation-only clock");
            live.Fork("B", point: "pending");
            live.Submit(new("add", -3), "b");
            live.Advance(110);
            live.Save(file);
            using var copy = new Timeline<Counter>(() => new(), "counter-v1", "trial", 10, 4, file);
            Check(copy.Branch == "B" && copy.Game.Value == 3 && copy.Game.Tick == 110 &&
                copy.Game.Hash() == copy.Read("B", cold: true).Hash() && copy.Read("A").Value == 6,
                "Simulation-only branch replay and cold restore");
        }
        finally { File.Delete(file); }
    }
}
