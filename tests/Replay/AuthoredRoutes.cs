using System.Text.Json;
using System.Text.Json.Nodes;
using Depot;
using Forge;

internal static partial class Program
{
    static void AuthoredRoutes()
    {
        Cell[] via = [new(-5,-3), new(-2,-3), new(-1,0), new(2,1), new(5,3)];
        var request = GridRoute.Create("route", via);
        Check(GridRoute.Read(request).SequenceEqual(via), "Waypoint serialization changed order.");
        Reject<ArgumentException>(() => GridRoute.Create("route", Enumerable.Repeat(via[0],65).ToArray()));
        foreach (var invalid in new[] {"null", "42", "{}", "[[]]", "[[1,2,3]]", "[[0,1.5]]",
            "[[1,2],[1,2]]", "[[1,2147483648]]", "[[1,\"2\"]]"})
            Reject<ArgumentException>(() => GridRoute.Read(JsonSerializer.Deserialize<JsonElement>(invalid)));

        foreach (var solver in new[] {"bfs","astar"})
        {
            Warehouse Create() => new(solver);
            using var s = new Session(Create,Contract,Name,World.TicksPerSecond,Seed);
            var editor = (IGridRouteEditor)s.Game;
            var before = Observe(s.Game);
            var preview = editor.PreviewRoute(via);
            Check(preview.BlockedBy == new Cell(0,0) && preview.Path.Last() == new Cell(-1,0)
                && preview.Path.Contains(via[0]) && preview.Path.Contains(via[1]), "Preview missed the obstruction.");
            Check(preview.BeyondObstacle[0] == new Cell(0,0) && preview.BeyondObstacle.Contains(via[^1])
                && preview.BeyondObstacle[^1] == preview.Goal, "Missing hypothetical path through gate.");
            Check(Observe(s.Game) == before && s.Revision == 0, "Preview committed a delivery.");
            foreach (var bad in new Cell[][] { [new(-4,1)], [new(6,0),new(2,0)], [new(100,0)] })
            {
                Reject<ArgumentException>(() => s.Submit(GridRoute.Create("route", bad)));
                Check(Observe(s.Game) == before && s.Revision == 0, "Invalid command changed history.");
            }
            s.Submit(request,"sketch");
            s.Advance(3);
            s.Snapshot("stride");
            var stride = Observe(s.Game);
            s.Advance(157);
            Check(s.Game.Waiting && s.Game.Score == 0, "Crossed the closed gate.");
            s.Submit(new("clear"));
            s.Advance(200);
            Check(s.Game.Score == 1 && s.Rejection == null, "Waypoints not resumed after unblocking.");
            var finish = Observe(s.Game);
            Check(Observe(s.Read("A",cold:true)) == finish, "Cold replay lost a waypoint.");
            s.Fork("alt",point:"stride");
            Check(Observe(s.Game) == stride, "Fork changed a partial step.");
            s.Submit(GridRoute.Create("route",[]));
            s.Submit(new("clear"));
            s.Advance(125);
            Check(s.Game.Score == 1 && Observe(s.Read("A")) == finish, "Reset leaked into the parent branch.");

            var world = World.Create(navigation: solver);
            world.Command("move",-5,-3);
            world.SetRoute(via);
            world.Step(100);
            Check(world.State=="Blocked", "Walked through a crate on a required cell.");
            world.Command("clear");
            var visited = new List<Cell>();
            for (int tick=101;tick<=425;tick++)
            {
                world.Step(tick);
                if (world.CourierX==MathF.Round(world.CourierX) && world.CourierZ==MathF.Round(world.CourierZ))
                    visited.Add(new Cell((int)world.CourierX,(int)world.CourierZ));
                var copy = World.Restore(world.Save(),solver);
                Check(copy.Hash()==world.Hash() && copy.Route.SequenceEqual(world.Route), $"Bad route suffix at {tick}.");
            }
            int index=0;
            foreach (var c in visited) if (index<via.Length && c==via[index]) index++;
            Check(index==via.Length && world.Delivered==1, "Missed a required cell.");
            world.SetRoute([new(5,3),new(-2,1)]);
            Check(!world.Carrying && world.Route.Contains((5,3)), "Lost the collection leg.");
            world.Step(428);
            float x=world.CourierX, z=world.CourierZ, yaw=world.Facing;
            world.SetRoute([new(5,-3)]);
            Check(x==world.CourierX && z==world.CourierZ && yaw==world.Facing, "Retarget snapped a stride.");
            var invalid = JsonNode.Parse(world.Save())!.AsObject();
            invalid["via"] = JsonNode.Parse("[{\"x\":4,\"z\":1}]");
            Reject<InvalidDataException>(() => World.Restore(JsonSerializer.SerializeToUtf8Bytes(invalid),solver));
            world.Step(1000);
            Check(world.Delivered==2, "Returning courier did not complete the next order.");
        }
    }
}
