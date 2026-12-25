using System.Text.Json;
using System.Text.Json.Nodes;
using Forge;
using HealIt.Simulation;

internal static class Comparison
{
    public static void Run()
    {
        const int seed = 42, checkpoint = 40, end = 140;
        var direct = new ClinicSimulation(seed, workerCount: 1);
        using var session = new Session(() => new HealAdapter(), HealAdapter.Contract, "clinic", HealAdapter.Hz, seed);
        var samples = new List<object>();
        Compare("start", direct, session.Game);

        SetReception(direct, 1, false);
        session.Submit(new("close"), "close", expected: 0);
        Check(session.Submit(new("close"), "close", expected: 0).GetProperty("duplicate").GetBoolean(), "Duplicate not recognized.");
        Reject<InvalidOperationException>(() => session.Submit(new("open"), "stale", expected: 0));
        Check(session.Revision == 1, "Rejected command changed the session revision.");
        Compare("close", direct, session.Game);

        Advance(direct, checkpoint);
        session.Advance(checkpoint);
        session.Snapshot("closed");
        var snapshot = direct.CaptureSaveImage();
        Check(direct.InspectReception().QueueCount > 0, "The fixture failed to exercise reception waiting.");
        Compare("closed", direct, session.Read("A", point: "closed"));
        string before = session.Game.Hash();
        foreach (string field in new[] { "contract", "hash" })
        {
            var invalid = JsonNode.Parse(session.Game.Save())!;
            invalid[field] = "incompatible";
            Reject<InvalidDataException>(() => session.Game.Restore(JsonSerializer.SerializeToUtf8Bytes(invalid)));
            Check(session.Game.Hash() == before, "Failed restore changed the live world.");
        }

        SetReception(direct, 2, true);
        session.Submit(new("open"), "open", expected: session.Revision);
        Compare("open", direct, session.Game);
        Advance(direct, end - checkpoint);
        session.Advance(end - checkpoint);
        Compare("A", direct, session.Game);
        Compare("A-cold", direct, session.Read("A", cold: true));

        var control = ClinicSimulation.RestoreSnapshot(snapshot.Snapshot.Span, workerCount: 1);
        session.Fork("B", point: "closed");
        Advance(control, end - checkpoint);
        session.Advance(end - checkpoint);
        Compare("B", control, session.Game);
        Compare("A-after-fork", direct, session.Read("A"));
        Check(control.ComputeWorldHash() != direct.ComputeWorldHash(), "Branches should differ.");
        Check(control.InspectReception().QueueCount > direct.InspectReception().QueueCount,
            "Reopening reception had no observable effect on its queue.");
        Console.WriteLine(Wire.Text(new
        {
            ok = true, seed, contract = HealAdapter.Contract, hz = HealAdapter.Hz, directWorkers = 1,
            forgeWorkers = 2, sameInputs = true, samples
        }));

        void Compare(string stage, ClinicSimulation expected, IGame actual)
        {
            var state = JsonSerializer.SerializeToElement(actual.Inspect(0), Wire.Json);
            var desk = expected.InspectReception();
            Check(expected.ComputeWorldHash() == actual.Hash(), $"World hash mismatch at {stage}.");
            Check(state.GetProperty("now").GetInt64() == expected.Now
                && state.GetProperty("worldRevision").GetUInt64() == expected.WorldRevision
                && state.GetProperty("waiting").GetInt32() == expected.Waiting
                && state.GetProperty("queueCount").GetInt32() == desk.QueueCount
                && state.GetProperty("receptionOpen").GetBoolean() == expected.ReceptionOpen
                && state.GetProperty("noRegistrar").GetBoolean() == desk.NoRegistrar,
                $"Reception state mismatch at {stage}.");
            var receipt = expected.SnapshotCommandHistory().Receipts.LastOrDefault()?.Result;
            Check(state.GetProperty("receipt").GetRawText() == JsonSerializer.Serialize(receipt, Wire.Json),
                $"Command receipt mismatch at {stage}.");
            samples.Add(new { stage, actual.Tick, expected.Waiting, desk.QueueCount, expected.ReceptionOpen, hash = actual.Hash() });
        }
    }

    private static void SetReception(ClinicSimulation sim, ulong id, bool open)
    {
        var result = sim.Submit(CommandEnvelope.Create(id, CommandActor.LocalPlayer,
            sim.WorldRevision, sim.Now, ClinicCommand.SetReceptionOpen, new ReceptionPayload(open)));
        Check(result.Accepted && result.CommandId == id, "Direct command rejected.");
    }

    private static void Advance(ClinicSimulation sim, int ticks)
    {
        for (int i = 0; i < ticks; i++)
            Check(sim.AdvanceWall(100_000) == ClockError.None, "Direct clock failed.");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
