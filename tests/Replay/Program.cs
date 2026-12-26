using System.Text.Json;
using Depot;
using Forge;

internal static partial class Program
{
    const string Contract = "depot-replay-check-v1", Name = "depot";
    const int Seed = 42, End = 1043, ForkTick = 43, DetourTick = 250;
    static Session Start(string? path = null) =>
        new(() => new Warehouse(), Contract, Name, World.TicksPerSecond, Seed, path);

    static void Main(string[] args)
    {
        if (args is ["--resume", var path])
        {
            Resume(path);
            return;
        }
        SimulationChecks.Run();
        AuthoredRoutes();
        SameTick();
        Rejections();
        var expected = ReferenceRun();
        foreach (int fps in new[] { 30, 60, 144 })
            Compare(expected, AtFrameRate(fps), $"{fps} Hz");

        var scratch = Directory.CreateTempSubdirectory("forge-replay-");
        object navigation;
        try
        {
            SimulationOnly(scratch.FullName);
            Persistence(scratch.FullName, expected);
            Branches(scratch.FullName, expected);
            navigation = NavigationChecks(scratch.FullName);
        }
        finally
        {
            foreach (string file in new[] { "recording.json", "corrupt.json", "fork.json", "solver.json" })
                File.Delete(Path.Combine(scratch.FullName, file));
            scratch.Delete();
        }
        Console.WriteLine(Wire.Text(new
        {
            ok = true, ticks = End, cadences = new[] { 30, 60, 144 }, final = expected[^1],
            firstBranchDifference = DetourTick, firstInjectedDifference = 137, navigation
        }));
    }

    static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    // Both observable diagnostics and the canonical state must agree. Keep the trace
    // compact so a cadence check does not need to retain hundreds of JSON documents.
    sealed record Sample(long Tick, string World, string Inspection, int Score);
    static Sample Observe(IGame game)
    {
        object[] views = [game.Inspect(0), game.Inspect(7), game.Inspect(18), game.Inspect(1), game.Inspect(2)];
        return new(game.Tick, game.Hash(), Wire.Digest(JsonSerializer.SerializeToUtf8Bytes(views, Wire.Json)), game.Score);
    }

    static long? Difference(Sample[] expected, Sample[] actual)
    {
        Check(expected.Length == actual.Length, "Incomplete trace.");
        for (int i = 0; i < expected.Length; i++)
            if (expected[i] != actual[i]) return expected[i].Tick;
        return null;
    }

    static void Compare(Sample[] expected, Sample[] actual, string label)
    {
        if (Difference(expected, actual) is long tick)
            throw new InvalidOperationException($"{label} diverged at tick {tick}: {expected[tick]} vs {actual[tick]}");
    }

    // Drive the game directly in natural order. The Session path below deliberately
    // queues the same inputs out of chronological order, across several snapshots.
    static Sample[] ReferenceRun()
    {
        var direct = new Warehouse();
        direct.Start(Seed);
        var trace = new Sample[End + 1];
        for (int tick = 0; tick <= End; tick++)
        {
            direct.Step(tick);
            switch (tick)
            {
                case 0 or 130: direct.Apply(new("dispatch")); break;
                case 60 or 190: direct.Apply(new("clear")); break;
                case 150: direct.Apply(new("block")); break;
            }
            trace[tick] = Observe(direct);
        }
        Check(trace[115].Score == 0 && trace[116].Score == 1
            && trace[341].Score == 1 && trace[342].Score == 2 && direct.Score == 2, "Unexpected completion times.");
        var changed = (Sample[])trace.Clone();
        changed[137] = trace[137] with { Inspection = "intentionally different" };
        changed[240] = trace[240] with { World = "later mismatch" };
        Check(Difference(trace, changed) == 137 && changed[^1] == trace[^1], "Missed a transient divergence.");
        return trace;
    }

    static void Queue(Session session)
    {
        session.Submit(new("dispatch"), "first", expected: 0);
        session.Submit(new("clear"), "reopen", at: 190);
        session.Submit(new("dispatch"), "second", at: 130);
        session.Submit(new("block"), "close", at: 150);
        session.Submit(new("clear"), "open", at: 60);
    }

    static Sample[] AtFrameRate(int fps)
    {
        using var session = Start();
        Queue(session);
        var trace = new Sample[End + 1];
        trace[0] = Observe(session.Game);
        int frames = (End * fps + World.TicksPerSecond - 1) / World.TicksPerSecond;
        for (int frame = 1; frame <= frames; frame++)
        {
            // Integer accumulation avoids introducing a rounding error in the harness.
            int tick = frame * World.TicksPerSecond / fps;
            long steps = tick - session.Game.Tick;
            session.Advance(steps);
            if (steps == 0) continue;
            if (tick is 17 or ForkTick or 60 or 130 or 148 or 174 or 238 or 276)
                session.Snapshot($"s{tick}");
            trace[tick] = Observe(session.Game);
        }
        Check(session.Game.Tick == End && session.Rejection is null, "Cadence missed a step or an input.");
        return trace;
    }

    static void Rejections()
    {
        using var session = Start();
        session.Submit(new("dispatch"), "id", expected: 0);
        var initial = Observe(session.Game);
        string before = session.Dump().GetRawText();
        Check(session.Submit(new("dispatch"), "id", expected: 0).GetProperty("duplicate").GetBoolean(), "Lost receipt.");
        Reject<InvalidOperationException>(() => session.Submit(new("clear"), "id"));
        Reject<InvalidOperationException>(() => session.Submit(new("clear"), "stale", expected: 0));
        Reject<ArgumentException>(() => session.Submit(new("move", 0, -3), "rack"));
        Reject<InvalidOperationException>(() => session.Submit(new("dispatch"), "duplicate-order"));
        Check(before == session.Dump().GetRawText() && session.Revision == 1 && initial == Observe(session.Game),
            "Rejected request changed the game or timeline.");

        // The destination is free at submission time, occupied by the courier at execution.
        session.Submit(new("move", -5, 0), "occupied", at: 8);
        session.Advance(8);
        Check(session.Rejection != null && Observe(session.Game) == Observe(session.Read("A", cold: true)),
            "A delayed rejection changed the world.");
        string? refusal = session.Rejection;
        session.Snapshot("refused");
        session.Switch("A");
        Check(session.Rejection == refusal, "Restoring from a snapshot dropped the delayed rejection.");
    }

    static void SameTick()
    {
        using var session = Start();
        session.Submit(new("dispatch"), "first");
        session.Advance(40);
        var blocked = Observe(session.Game);
        session.Snapshot("before");
        session.Submit(new("clear"), "clear");
        session.Snapshot("after");
        var walking = Observe(session.Game);
        Check(blocked != walking && blocked.Tick == walking.Tick, "Missing same-tick state change.");
        foreach (bool cold in new[] { false, true })
        {
            Check(Observe(session.Read("A", point: "before", cold: cold)) == blocked, "Named snapshot leaked a later action.");
            Check(Observe(session.Read("A", tick: 40, cold: cold)) == walking, "Historical tick missed its last command.");
        }
        session.Fork("before-clear", point: "before");
        session.Advance(60);
        Check(session.Game.Score == 0 && Observe(session.Read("A")) == walking,
            "Same-tick fork inherited an input issued after its snapshot.");
    }
}
