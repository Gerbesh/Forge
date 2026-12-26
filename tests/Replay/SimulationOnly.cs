using Forge;
using System.Text.Json;

internal static partial class Program
{
    // A simulation with no geometry, UI, camera or interaction methods.
    sealed class Counter : ISimulation
    {
        public long Tick { get; private set; }
        public int Value { get; private set; }
        public bool FailSave { get; set; }
        public void Start(int seed) => Value = seed;
        public void Step(long tick) => Tick = tick;
        public void Apply(Input input)
        {
            Value += input.X;
            if (input.Action == "reject") throw new InvalidOperationException("rejected");
        }
        public byte[] Save() => FailSave ? throw new IOException("injected snapshot failure")
            : JsonSerializer.SerializeToUtf8Bytes(new long[] { Tick, Value });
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
            using var refused = new Timeline<Counter>(() => new(), "counter-v1", "reject", 10, 4);
            refused.Submit(new("add", 1), "first", at: 5);
            refused.Submit(new("reject", 30), "deferred", at: 5);
            refused.Submit(new("add", 2), "last", at: 5);
            refused.Advance(10);
            Check(refused.Game.Value == 7 && refused.Rejection == "5: rejected" &&
                refused.Read("A", cold: true).Hash() == refused.Game.Hash(),
                "A failed scheduled input must roll back only its own changes");
            string before = refused.Dump().GetRawText();
            refused.Game.FailSave = true;
            Reject<IOException>(() => refused.Submit(new("add", 3), "unrecorded"));
            refused.Game.FailSave = false;
            Check(refused.Dump().GetRawText() == before && refused.Game.Value == 7,
                "A snapshot failure must leave the command log unchanged");
            refused.Submit(new("add", 3), "unrecorded");
            Check(refused.Game.Value == 10, "A failed command must allow a retry with the same key");
            refused.Submit(new("add", 1), "late", at: 15);
            before = refused.Dump().GetRawText();
            refused.Game.FailSave = true;
            Reject<IOException>(() => refused.Advance(10));
            Check(refused.Game.Tick == 10 && refused.Game.Value == 10 && before == refused.Dump().GetRawText(),
                "Failed advance must restore clock, game and pending input");
            refused.Advance(10);
            Check(refused.Game.Tick == 20 && refused.Game.Value == 11, "Lost pending input on retry");

            using var live = new Timeline<Counter>(() => new(), "counter-v1", "trial", 10, 4)
                { Context = JsonSerializer.SerializeToElement(new { map = "harbor" }) };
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
            using var independent = Timeline<Counter>.Open(file, "trial", settings =>
            {
                Check(settings.Hz == 10 && settings.Seed == 4 &&
                    settings.Context?.GetProperty("map").GetString() == "harbor", "Missing host settings");
                return (() => new Counter(), "counter-v1");
            });
            Check(independent.Game.Hash() == live.Game.Hash(), "Opened a different recording");
            Reject<InvalidDataException>(() => new Timeline<Counter>(() => new(), "counter-v1", "trial", 5, 4, file));
            Reject<InvalidDataException>(() => Timeline<Counter>.Open(file, "trial", _ => (() => new(), "other")));
            var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(file))!;
            document["settings"]!["seed"] = 5;
            File.WriteAllText(file, document.ToJsonString());
            Reject<InvalidDataException>(() => Timeline<Counter>.Open(file, "trial", _ => throw new Exception("Bound corrupt data")));
            document.AsObject().Remove("settings");
            document.AsObject().Remove("settingsHash");
            File.WriteAllText(file, document.ToJsonString());
            using var old = new Timeline<Counter>(() => new(), "counter-v1", "trial", 10, 4, file);
            Check(old.Game.Hash() == live.Game.Hash(), "Pre-settings recording failed to load");
            File.Delete(file);
            Reject<FileNotFoundException>(() => Timeline<Counter>.Open(file, "trial", _ => throw new Exception("Missing file")));
        }
        finally { File.Delete(file); }
    }
}
