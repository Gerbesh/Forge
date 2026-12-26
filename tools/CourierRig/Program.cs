using System.Numerics;
using System.Text.Json;
using Forge;

namespace Depot;

public static partial class Scene
{
    internal static object RestMesh(CourierPaint paint, CourierPose rest)
    {
        var mesh = new Mesh();
        var groups = new List<(string Joint,int Start)>();
        Body(mesh, paint, rest with { Root = new(Vector3.Zero, Quaternion.Identity), Yaw = 0 }, groups);
        return new
        {
            groups = groups.Select(g => new { joint = g.Joint, start = g.Start }),
            vertices = mesh.Points.Select(v => new[] {v.Position.X,v.Position.Y,v.Position.Z,
                v.Normal.X,v.Normal.Y,v.Normal.Z,v.Color.X,v.Color.Y,v.Color.Z})
        };
    }
}

internal static partial class Program
{
    static IEnumerable<object> Bones(CourierPose p)
    {
        static object Joint(string name, string? parent, Vector3 v, Quaternion? orientation = null)
        {
            var q = orientation ?? Quaternion.Identity;
            return new { name, parent, position = new[] {v.X,v.Y,v.Z}, rotation = new[] {q.X,q.Y,q.Z,q.W} };
        }
        static Quaternion Aim(Vector3 a, Vector3 b)
        {
            var axis = Vector3.Normalize(b-a);
            var down = -Vector3.UnitY;
            return Quaternion.Normalize(new(Vector3.Cross(down,axis), 1+Vector3.Dot(down,axis)));
        }
        yield return Joint("Hips",null,p.Pelvis.Position);
        yield return Joint("Chest","Hips",p.Chest.Position);
        yield return Joint("Head","Chest",p.Head.Position,p.Head.Rotation);
        foreach (var (side,limb) in new[] { (".L",p.Left), (".R",p.Right) })
        {
            var leg = limb.Leg;
            yield return Joint("Thigh"+side,"Hips",leg.Root,Aim(leg.Root,leg.Joint));
            yield return Joint("Shin"+side,"Thigh"+side,leg.Joint,Aim(leg.Joint,leg.Tip));
            yield return Joint("Knee"+side,"Shin"+side,leg.Joint);
            yield return Joint("Boot"+side,"Shin"+side,leg.Tip);
            var arm = limb.Arm;
            yield return Joint("Shoulder"+side,"Chest",arm.Root);
            yield return Joint("Arm"+side,"Shoulder"+side,arm.Root,Aim(arm.Root,arm.Joint));
            yield return Joint("Sleeve"+side,"Arm"+side,arm.Joint,Aim(arm.Joint,arm.Tip));
            yield return Joint("Hand"+side,"Sleeve"+side,arm.Tip);
        }
    }

    static object Export(string project)
    {
        var content = new GameContent(project, "bfs", "en", new Dictionary<string,string>());
        var style = CourierStyle.Load(content);
        var poses = new CourierPose?[CourierSkin.Frames];
        var world = World.Create();
        void Capture()
        {
            poses[CourierSkin.Frame(world)] ??= CourierPose.Sample(world,style.Motion);
        }
        Capture();
        world.Command("dispatch");
        for (int tick = 0; tick <= 150; tick++)
        {
            world.Step(tick);
            Capture();
            if (tick == 40) world.Command("clear");
            if (tick == 96)
            {
                world.Command("block");
                world.Command("dispatch");
                Capture();
            }
        }
        if (poses.Any(p => !p.HasValue)) throw new InvalidDataException("Incomplete courier motion cycle");
        return new { fps = World.TicksPerSecond, body = Scene.RestMesh(style.Paint,poses[0]!.Value),
            frames = poses.Select(p => Bones(p!.Value)) };
    }

    static void Main(string[] args)
    {
        var report = args[0] switch
        {
            "export" => Export(args[1]),
            "check" => Verify(args[1],args[3]),
            _ => throw new ArgumentException("Expected export or check")
        };
        File.WriteAllBytes(args[2],JsonSerializer.SerializeToUtf8Bytes(report));
    }
}
