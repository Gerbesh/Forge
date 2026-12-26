using Forge;

namespace Depot;

/// <summary>Optional Blender take. A frame belongs to a motion and a distance, never to the wall clock.</summary>
internal sealed class CourierSkin
{
    internal const int Frames = 35;
    internal readonly SkinnedMesh Model;
    internal readonly SkinPose Pose;
    internal readonly string Clip;
    readonly string source;

    internal CourierSkin(GameContent content, ResourceReference asset)
    {
        source = asset.Path;
        if (!source.EndsWith("/manifest.json", StringComparison.Ordinal))
            throw new InvalidDataException("Expected a courier skin manifest");
        Model = content.Resource(asset, path => SkinnedMesh.Load(Path.GetDirectoryName(path)!));
        if (Model.ClipNames.Count() != 1) throw new InvalidDataException("Expected one courier action");
        Clip = Model.ClipNames.Single();
        if (Math.Abs(Model.Duration(Clip) * World.TicksPerSecond - (Frames - 1)) > .001f)
            throw new InvalidDataException("Expected a 35-frame courier action at 20 fps");
        Pose = Model.CreatePose();
    }

    internal static int Frame(World world)
    {
        if (!world.Moving)
            return world.State == "Blocked" ? world.Carrying ? 33 : 34 : 0;
        int step = (int)MathF.Round(CourierPose.Phase(world) * World.TicksPerCell);
        if (!world.Carrying) return 25 + step;
        if (world.CourierZ == 0 && MathF.Sin(world.Facing) > .99f)
        {
            if (world.CourierX < -5) return 1 + step;
            if (world.CourierX >= 5) return 17 + step;
        }
        return 9 + step;
    }

    internal object Describe(World world)
    {
        int frame = Frame(world);
        Pose.Sample(Clip, frame / (float)World.TicksPerSecond);
        var joints = Model.JointNames.ToDictionary(name => name, name =>
        {
            var m = Pose.Joint(Model.JointIndex(name));
            return new[] {m.M11,m.M12,m.M13,m.M21,m.M22,m.M23,m.M31,m.M32,m.M33,m.M41,m.M42,m.M43};
        });
        return new { source, clip = Clip, frame, bones = joints.Count, triangles = Model.TriangleCount,
            modelSpaceJoints = joints };
    }

    internal void Draw(Mesh builder, World world, CourierPose actor)
    {
        Pose.Sample(Clip, Frame(world) / (float)World.TicksPerSecond);
        Pose.AppendTo(builder.Points, 7, actor.Root);
    }
}
