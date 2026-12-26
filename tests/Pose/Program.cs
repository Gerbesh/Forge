using System.Numerics;
using System.Text.Json;
using Depot;
using Forge;

const float tolerance = 0.00005f;
static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}
static bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < tolerance;
static void Links(TwoBoneChain bones, float first, float second)
{
    Check(MathF.Abs(Vector3.Distance(bones.Root, bones.Joint) - first) < tolerance
        && MathF.Abs(Vector3.Distance(bones.Joint, bones.Tip) - second) < tolerance, "Bone length changed.");
}

var extended = Skeleton.Solve(Vector3.Zero, 4 * Vector3.UnitZ, Vector3.UnitZ, 1, 2);
Links(extended, 1, 2);
Check(extended.Limited && Near(extended.Tip, 3 * Vector3.UnitZ), "Overextension.");
var folded = Skeleton.Solve(Vector3.Zero, Vector3.Zero, Vector3.Zero, 1, 1);
Links(folded, 1, 1);
Check(!folded.Limited && folded.Tip == Vector3.Zero, "Folded chain.");
var tooClose = Skeleton.Solve(Vector3.Zero, .25f * Vector3.UnitX, Vector3.UnitX, 1, 2);
Links(tooClose, 1, 2);
Check(tooClose.Limited && Near(tooClose.Tip, Vector3.UnitX), "Unreachable inner target.");

int samples = 0, meshChecks = 0, anchored = 0;
var extremes = (from bounce in new[] {.020f,.032f}
                from lift in new[] {.08f,.15f}
                from swing in new[] {.1f,.22f}
                select new CourierMotion(1, bounce, lift, swing, .12f, .55f)).ToArray();
var game = new Warehouse();
game.Start(42);
CourierPose? prior = null;
Check(CourierPose.Sample(World.Restore(game.Save())).Motion == "Idle", "Idle pose.");
game.Apply(new("dispatch"));
for (int tick = 0; tick <= 322; tick++)
{
    game.Step(tick);
    if (tick == 60) game.Apply(new("clear"));
    if (tick == 130) game.Apply(new("dispatch"));
    string hash = game.Hash();
    var world = World.Restore(game.Save());
    var pose = CourierPose.Sample(world);
    foreach (var gait in extremes)
    {
        var variant = CourierPose.Sample(world, gait);
        Check(variant.Motion == pose.Motion && variant.Holding == pose.Holding, "Style changed action.");
        foreach (var limb in new[] {variant.Left, variant.Right})
        {
            Check(!limb.Arm.Limited && !limb.Leg.Limited, $"Gait exceeded rig reach at {tick}.");
            Check(!world.Carrying || limb.TouchingParcel, $"Gait dropped parcel at {tick}.");
            Check(limb.Sole.Y >= CourierPose.Floor - tolerance, $"Gait crossed floor at {tick}.");
        }
        Check(variant.Left.Planted == pose.Left.Planted && variant.Right.Planted == pose.Right.Planted,
            $"Gait changed support phase at {tick}.");
    }
    var inspect = JsonSerializer.SerializeToElement(game.Inspect(7), Wire.Json);
    var view = inspect.GetProperty("pose");
    Check(inspect.GetProperty("tick").GetInt64() == tick && inspect.GetProperty("id").GetInt32() == 7
        && inspect.GetProperty("state").GetString() == world.State && view.GetProperty("tick").GetInt64() == tick,
        $"Stale entity or pose at {tick}.");
    var replay = new Warehouse();
    replay.Restore(game.Save());
    Check(Wire.Text(replay.Inspect(7)) == inspect.GetRawText(), $"Pose changed on restore at {tick}.");
    Check(pose.Left.Planted || pose.Right.Planted, $"No support at {tick}.");
    if (!world.Moving) Check(pose.Left.Planted && pose.Right.Planted, $"Unstable stop at {tick}.");
    foreach (var (side, limb) in new[] { ("left", pose.Left), ("right", pose.Right) })
    {
        Links(limb.Arm, CourierPose.UpperArm, CourierPose.Forearm);
        Links(limb.Leg, CourierPose.Thigh, CourierPose.Shin);
        Check(!limb.Arm.Limited && !limb.Leg.Limited, $"Unreachable {side} target at {tick}.");
        Check(view.GetProperty("arms").GetProperty(side).GetProperty("contact").GetBoolean() == world.Carrying
            && (!world.Carrying || limb.TouchingParcel), $"Grip mismatch at {tick}.");
        Check(limb.Sole.Y >= CourierPose.Floor - tolerance, $"Foot through floor at {tick}.");
        if (prior is { } last && world.Moving && last.Motion is not ("Delivered" or "Idle"))
        {
            var old = side == "left" ? last.Left : last.Right;
            if (old.Planted && limb.Planted)
            {
                Check(Near(last.Root.Point(old.Sole), pose.Root.Point(limb.Sole)), $"Sliding {side} sole at {tick}.");
                anchored++;
            }
        }
    }
    string? expected = tick switch
    {
        0 or 226 => "Pickup", 20 or 75 => "Carry", 40 or 59 => "Blocked",
        115 or 321 => "Handoff", 116 or 322 => "Delivered", 140 => "Return", _ => null
    };
    if (expected != null)
    {
        Check(pose.Motion == expected, $"Unexpected motion at {tick}.");
        var points = game.Triangles(0).Where(v => v.Id == 7).Select(v => v.Position).ToArray();
        foreach (var limb in new[] { pose.Left, pose.Right })
        {
            foreach (var joint in new[] { limb.Arm.Joint, limb.Arm.Tip, limb.Leg.Joint, limb.Leg.Tip })
                Check(points.Any(p => Near(p, pose.Root.Point(joint))), $"Mesh disconnected from joint at {tick}.");
            if (pose.Holding)
                Check(points.Any(p => Near(p, pose.Root.Point(limb.Grip))), $"Glove missed parcel at {tick}.");
        }
        meshChecks++;
    }
    Check(hash == game.Hash(), "Rendering or inspection altered simulation state.");
    prior = pose;
    samples++;
}
Check(game.Score == 2 && anchored > 200, "Delivery or support coverage missing.");
Console.WriteLine(Wire.Text(new { ok = true, samples, variantSamples = samples * extremes.Length, meshChecks, anchored, deliveries = game.Score }));
