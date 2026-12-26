using System.Numerics;
using Forge;

namespace Depot;

internal static partial class Program
{
    const float Tolerance = .00005f;
    static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidDataException(detail);
    }

    // Blender splits normals and material boundaries on export. Compare positions in
    // both directions so neither an omitted part nor extra geometry passes unnoticed.
    static float Distance(Vector3[] source, Vector3[] destination)
    {
        static int Cell(float x) => (int)MathF.Floor(x / (.001f));
        var bins = destination.ToLookup(p => (Cell(p.X),Cell(p.Y),Cell(p.Z)));
        float worst = 0;
        foreach (var p in source)
        {
            float best = float.PositiveInfinity;
            for (int x = Cell(p.X-Tolerance); x <= Cell(p.X+Tolerance); x++)
            for (int y = Cell(p.Y-Tolerance); y <= Cell(p.Y+Tolerance); y++)
            for (int z = Cell(p.Z-Tolerance); z <= Cell(p.Z+Tolerance); z++)
                foreach (var q in bins[(x,y,z)]) best = MathF.Min(best,Vector3.Distance(p,q));
            Check(best <= Tolerance, $"No counterpart for {p} in the other mesh");
            worst = MathF.Max(worst,best);
        }
        return worst;
    }

    static object Compare(CourierSkin actor, string reference)
    {
        using var input = new BinaryReader(File.OpenRead(reference));
        int frames = input.ReadInt32(), count = input.ReadInt32();
        Check(frames == CourierSkin.Frames && count > 0, "Invalid Blender sample count");
        var samples = new Vector3[frames][];
        float worst = 0;
        for (int f = 0; f < frames; f++)
        {
            var expected = new Vector3[count];
            for (int i = 0; i < count; ++i)
                expected[i] = new(input.ReadSingle(), input.ReadSingle(), input.ReadSingle());
            actor.Pose.Sample(actor.Clip, f/(float)World.TicksPerSecond);
            var actual = samples[f] = Enumerable.Range(0,actor.Model.VertexCount).Select(actor.Pose.Position).ToArray();
            try
            {
                worst = MathF.Max(worst,MathF.Max(Distance(expected,actual), Distance(actual,expected)));
            }
            catch (InvalidDataException ex) { throw new InvalidDataException($"Frame {f}: {ex.Message}",ex); }
        }
        Check(input.BaseStream.Position == input.BaseStream.Length, "Trailing reference points");
        for (int f = frames-1; f >= 0; --f)
        {
            actor.Pose.Sample(actor.Clip, f/(float)World.TicksPerSecond);
            for (int v = 0; v < actor.Model.VertexCount; v++)
                Check(samples[f][v] == actor.Pose.Position(v), "Seek changed a skinned vertex");
        }
        return new { frames, blenderPoints = frames*count, forgePoints = frames*actor.Model.VertexCount,
                     worstMetres = worst, toleranceMetres = Tolerance, exactReverse = true };
    }

    static object Delivery(CourierStyle style, string solver)
    {
        var skin = style.Skin!;
        var mesh = new Mesh();
        var seen = new HashSet<int>();
        var world = World.Create(42,solver);
        int grips = 0, supports = 0;
        float maxError = 0;
        for (int tick = 0; tick <= 322; ++tick)
        {
            world.Step(tick);
            if (tick == 1 || tick == 120) world.Command("dispatch");
            if (tick == 60 || tick == 170) world.Command("clear");
            if (tick == 119) world.Command("block");
            var snapshot = world.Save();
            seen.Add(CourierSkin.Frame(world));
            var pose = CourierPose.Sample(world,style.Motion);
            mesh.Points.Clear();
            skin.Draw(mesh,world,pose);
            Check(mesh.Points.Count == skin.Model.TriangleCount*3 && mesh.Points.All(v =>
                v.Id == 7 && MathF.Abs(v.Normal.LengthSquared()-1)<.001f && v.Position.Y >= CourierPose.Floor-Tolerance),
                $"Invalid rendered vertex at {tick}");
            foreach (var (suffix,limb) in new[] { (".L",pose.Left), (".R",pose.Right) })
            {
                void Joint(string name, Vector3 target)
                {
                    var joint = skin.Pose.Joint(skin.Model.JointIndex(name+suffix));
                    float error = Vector3.Distance(joint.Translation,target);
                    Check(error <= Tolerance, $"Lost {name}{suffix} contact at tick {tick}: {error}");
                    maxError = MathF.Max(maxError,error);
                }
                Joint("Arm",limb.Arm.Root);
                Joint("Sleeve",limb.Arm.Joint);
                Joint("Hand",limb.Arm.Tip);
                Joint("Shin",limb.Leg.Joint);
                Joint("Boot",limb.Leg.Tip);
                if (limb.Planted)
                {
                    var center = pose.Root.Point(limb.Sole);
                    Check(mesh.Points.Any(v => Math.Abs(v.Position.Y-CourierPose.Floor) <= Tolerance &&
                        Vector3.Distance(v.Position,center) < .15f), $"Floating sole at {tick}");
                    supports++;
                }
                if (pose.Holding)
                {
                    var contact = pose.Root.Point(limb.Grip);
                    Check(mesh.Points.Any(v => Vector3.Distance(v.Position,contact) <= Tolerance), $"Missed box at {tick}");
                    grips++;
                }
            }
            Check(snapshot.SequenceEqual(world.Save()), "Rendering mutated simulation");
            world = World.Restore(snapshot,solver);
        }
        Check(world.Delivered == 2 && seen.Count == CourierSkin.Frames, "Missing delivery or pose");
        return new { solver, delivered = world.Delivered, samples = 323, frames = seen.Count, supports, grips,
                     worstJointMetres = maxError, hash = world.Hash() };
    }

    static object Verify(string project, string reference)
    {
        var content = new GameContent(project, "bfs", "en", new Dictionary<string,string>());
        var style = CourierStyle.Load(content);
        if (style.Skin is not { } skin) throw new InvalidDataException("No courier model");
        return new { comparison = Compare(skin,reference), routes = new[] { Delivery(style,"bfs"), Delivery(style,"astar") } };
    }
}
