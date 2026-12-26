using System.Text.Json;
using System.Text.Json.Nodes;

namespace Depot;

/// <summary>Headless regression checks for the depot sample. No renderer or wall clock required.</summary>
public static class SimulationChecks
{
    public static void Run()
    {
        var initial = World.Create();
        foreach (var id in new uint[] { 0, 1, 2, 7, 18 })
            Check(JsonSerializer.SerializeToElement(initial.Inspect(id)).GetProperty("id").GetUInt32() == id, "Missing entity.");
        foreach (var (x, z) in initial.Walls)
            Check(!initial.CanPlace(x, z) && initial.Inspect(World.WallId(x, z)) != null, "Rack not reserved.");
        foreach (var (x, z) in new[] { (-6, 0), (6, 0), (-7, 0), (7, 0), (-8, 4), (0, -3), (9, 0), (1, -5) })
            Reject(initial, () => initial.Command("move", x, z));
        Reject(initial, () => initial.Command("unknown"));
        initial.Command("dispatch");
        Reject(initial, () => initial.Command("dispatch"));
        initial.Step(39);
        Check(initial.Moving && initial.CourierX < -1, "Courier stopped early.");
        initial.Step(40);
        Check(initial.State == "Blocked" && initial.CourierX == -1 && initial.CourierZ == 0, "Missed the gate.");
        initial.Step(100);
        var report = JsonSerializer.SerializeToElement(initial.Inspect(7));
        Check(report.GetProperty("blockedBy").GetUInt32() == 18 && report.GetProperty("blockedSeconds").GetDouble() == 3,
            "Incorrect obstruction or waiting time.");

        // A physically free approach can be on the other side of a blocked aisle.
        foreach (var solver in new[] {"bfs","astar"})
        {
            var probe = World.Create(navigation: solver);
            probe.Command("dispatch");
            probe.Step(39);
            Check(probe.ProbeApproach(-1,0) == new World.Approach(false,true,0), "Missed committed step.");
            probe.Step(40);
            byte[] unchanged = probe.Save();
            Check(probe.ProbeApproach(3,1) == new World.Approach(true,false,null), "Crossed a closed gate.");
            Check(probe.ProbeApproach(-3,1) == new World.Approach(true,true,3), "Lost walkable left aisle.");
            foreach (var cell in new[] {(0,0), (4,1), (12,1)})
                Check(probe.ProbeApproach(cell.Item1,cell.Item2) == new World.Approach(false,false,null),
                    "Invalid interaction point was traversable.");
            Check(probe.Save().SequenceEqual(unchanged), "Approach preview changed the simulation.");
            probe.Command("clear");
            Check(probe.ProbeApproach(3,1) == new World.Approach(true,true,5), "Still blocked after clearing.");
            probe.Command("move",3,1);
            Check(probe.ProbeApproach(3,1) == new World.Approach(false,false,null), "Crate occupies approach.");
        }

        var checkpoint = initial.Save();
        var a = World.Restore(checkpoint);
        var b = World.Restore(checkpoint);
        a.Command("clear");
        a.Step(156);
        Check(a.State == "Delivered" && a.Delivered == 1 && !a.Carrying && a.CourierX == 6, "Drop-off failed.");
        b.Step(156);
        Check(b.State == "Blocked" && initial.Save().SequenceEqual(checkpoint), "Branches leaked state.");
        a.Step(1_000_000);
        Check(a.Delivered == 1, "One parcel paid twice.");
        a.Command("dispatch");
        Check(!a.Carrying && a.Moving, "Courier must collect a fresh parcel.");
        a.Command("block");
        a.Step(1_000_040);
        Check(a.CourierX == 1 && a.State == "Blocked" && !a.Carrying, "Return route missed the crate.");
        a.Command("clear");
        a.Step(1_000_096);
        Check(a.Carrying && a.CourierX == -6, "Second parcel missing.");
        a.Step(1_000_192);
        Check(a.Delivered == 2 && !a.Moving, "Second order was not delivered exactly once.");
        Reject(a, () => a.Step(0));

        foreach (int seed in new[] { 42, 43 })
        {
            var detour = World.Create(seed);
            detour.Command("dispatch");
            detour.Step(3);
            float before = detour.CourierX;
            Reject(detour, () => detour.Command("move", -5, 0));
            detour.Command("move", -4, 0);
            Check(detour.CourierX == before && detour.Route.Any(p => Math.Abs(p.Z) >= 3), "Expected a continuous detour.");
            var jump = World.Restore(detour.Save());
            jump.Step(144);
            for (long tick = 4; tick <= 144; tick++)
            {
                detour.Step(tick);
                Check(detour.CourierX != -4 || detour.CourierZ != 0, "Courier walked through crate.");
                var copy = World.Restore(detour.Save());
                Check(copy.Hash() == detour.Hash() && copy.Route.SequenceEqual(detour.Route), "Restored route diverged.");
            }
            Check(jump.Delivered == 1 && jump.Hash() == detour.Hash(), "Bulk stepping changed the outcome.");
        }

        var invalid = JsonNode.Parse(checkpoint)!;
        invalid["schema"] = 99;
        Reject(initial, () => World.Restore(JsonSerializer.SerializeToUtf8Bytes(invalid)));
        invalid["schema"] = 1;
        invalid["progress"] = -1;
        Reject(initial, () => World.Restore(JsonSerializer.SerializeToUtf8Bytes(invalid)));
    }

    private static void Reject(World world, Action action)
    {
        string before = world.Hash();
        try { action(); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException)
        {
            Check(before == world.Hash(), "A rejected operation mutated the world.");
            return;
        }
        throw new InvalidOperationException("Expected depot operation to fail.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
