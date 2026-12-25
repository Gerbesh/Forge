using System.Text.Json;
using Depot;
using Forge;

internal static partial class Program
{
    static object NavigationChecks(string directory)
    {
        Reject<ArgumentException>(() => World.Create(navigation: "unknown"));
        Reject<ArgumentException>(() => World.Restore(World.Create().Save(), "unknown"));
        int Expanded(string id)
        {
            var solver = GridNavigation.Create(id);
            var column = new GridQuery(1, 4, 0, 3, _ => true);
            Check(solver.Search(column).Cells is [1, 2, 3], "Broken one-column route.");
            Check(solver.Search(new GridQuery(3, 2, 2, 3, i => i is 2 or 3)).Cells is null, "Row wraparound.");
            Check(solver.Search(column with { Goal = 0 }).Cells is [], "A stationary route should be empty.");

            var game = World.Create(navigation: id);
            game.Command("dispatch");
            var blocked = Search(game.Inspect(7));
            Check(!blocked.GetProperty("reachable").GetBoolean() && blocked.GetProperty("fallbackExpanded").GetInt32() > 0,
                "Missing counterfactual route when the gate is obstructed.");
            game.Command("clear");
            var open = Search(game.Inspect(0));
            Check(open.GetProperty("algorithm").GetString() == id && open.GetProperty("remainingCells").GetInt32() == 12
                && open.GetProperty("reachable").GetBoolean() && open.GetProperty("fallbackExpanded").GetInt32() == 0,
                "Wrong navigation diagnostics.");
            return open.GetProperty("expanded").GetInt32();
        }

        int bfs = Expanded("bfs"), astar = Expanded("astar");
        Check(astar == 13 && bfs > astar, "Expected A* to expand only the straight corridor.");
        int cases = 0, blocked = 0;
        var walls = World.Create().Walls.ToHashSet();
        foreach (int seed in new[] { 42, 43 })
        for (int x = -8; x <= 8; x++)
        for (int z = -4; z <= 4; z++)
        {
            var a = World.Create(seed, "bfs");
            if (!a.CanPlace(x, z)) continue;
            var b = World.Create(seed, "astar");
            cases++;
            foreach (var world in new[] { a, b })
            {
                world.Command("move", x, z);
                world.Command("dispatch");
            }
            Check(a.Route.SequenceEqual(b.Route), $"Solver tie-break mismatch near ({x},{z}).");
            int cells = a.Route.Count();
            if (x == -4 && z == 0)
                Check(cells == 18 && a.Route.Contains((-4, seed == 42 ? -3 : 3)), "Wrong symmetric bypass.");
            for (int tick = 0; tick <= cells * World.TicksPerCell; tick++)
            {
                a.Step(tick);
                b.Step(tick);
                Check(a.CourierX == b.CourierX && a.CourierZ == b.CourierZ && a.State == b.State
                    && a.Hash() == b.Hash(), $"Solver trace mismatch near ({x},{z}) at {tick}.");
                if (tick % World.TicksPerCell == 0)
                {
                    var cell = ((int)a.CourierX, (int)a.CourierZ);
                    Check(cell != (x, z) && !walls.Contains(cell), $"Route crossed an obstacle at {cell}.");
                }
            }
            if (a.State == "Blocked")
            {
                blocked++;
                Check(z == 0 && Math.Abs(x) <= 1 && a.Delivered == 0, "A passable crate blocked the courier.");
                foreach (var world in new[] { a, b })
                {
                    world.Command("clear");
                    world.Step(200);
                }
            }
            Check(a.Delivered == 1 && a.Hash() == b.Hash(), "Solvers disagreed at delivery.");
        }
        Check(cases == 250 && blocked == 6, "Unexpected placement coverage.");
        SwapSolver(Path.Combine(directory, "solver.json"));
        return new { cases, blocked, straightExpanded = new { bfs, astar }, crossSolverReplay = true };
    }

    static JsonElement Search(object report) =>
        JsonSerializer.SerializeToElement(report, Wire.Json).GetProperty("search");

    static void SwapSolver(string path)
    {
        Session Load(string solver) => new(() => new Warehouse(solver), Contract, Name, World.TicksPerSecond, Seed, path);
        using var bfs = Load("bfs");
        bfs.Submit(new("dispatch"), "begin");
        bfs.Submit(new("move", -4, 0), "reroute", at: 3);
        bfs.Submit(new("dispatch"), "return", at: 155);
        bfs.Submit(new("block"), "close", at: 180);
        bfs.Submit(new("clear"), "open", at: 210);
        bfs.Advance(53);
        bfs.Snapshot("stride");
        bfs.Save(path);

        using var astar = Load("astar");
        Check(Search(astar.Game.Inspect(7)).GetProperty("algorithm").GetString() == "astar", "Solver not replaced.");
        for (int tick = 53; tick <= 362; tick++)
        {
            if (tick > 53) { bfs.Advance(1); astar.Advance(1); }
            Check(bfs.Game.Hash() == astar.Game.Hash() && bfs.Game.Score == astar.Game.Score,
                $"Swapping solver changed state at {tick}.");
            if (tick is 53 or 144 or 195 or 210 or 266 or 362)
            {
                foreach (var session in new[] { bfs, astar })
                {
                    var current = Observe(session.Game);
                    Check(current == Observe(session.Read("A")) && current == Observe(session.Read("A", cold: true)),
                        $"Replayed navigation diagnostics differ at {tick}.");
                }
            }
            if (tick == 195)
            {
                Check(astar.Game.Waiting, "Return route should be blocked.");
                astar.Snapshot("waiting");
                astar.Save(path);
                using var reverse = Load("bfs");
                Check(Observe(reverse.Game) == Observe(bfs.Game), "A* to BFS restore changed the waiting courier.");
            }
        }
        Check(astar.Game.Score == 2 && astar.Rejection is null && bfs.Rejection is null, "Missing delivery after swap.");
    }
}
