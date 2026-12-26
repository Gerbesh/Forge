using System.Numerics;
using Forge;

namespace Depot;

/// <summary>Rig in actor-local coordinates, rebuilt from the authoritative position.</summary>
internal readonly record struct CourierPose(
    BoneFrame Root, float Yaw, BoneFrame Pelvis, BoneFrame Chest, BoneFrame Head, float HeadTurn,
    Limbs Left, Limbs Right, Vector3 ParcelBottom, bool Holding, string Motion)
{
    public const float Thigh = .26f, Shin = .25f, UpperArm = .271f, Forearm = .264f;
    public const float GloveRadius = .079f, Floor = .001f, AnkleHeight = .129f;
    public static readonly Vector3 ParcelSize = new(.45f, .31f, .324f);

    internal static float Phase(World world)
    {
        float travel = world.CourierX * MathF.Round(MathF.Sin(world.Facing))
                     + world.CourierZ * MathF.Round(MathF.Cos(world.Facing));
        return travel - MathF.Floor(travel);
    }

    public static CourierPose Sample(World world, CourierMotion? settings = null)
    {
        var gait = settings ?? CourierStyle.Default.Motion;
        float yaw = world.Moving || world.Carrying ? world.Facing : .57f;
        float transfer = 0;
        if (world.Carrying && world.Moving && world.CourierZ == 0 && MathF.Sin(yaw) > .99f)
        {
            transfer = Smooth((MathF.Abs(world.CourierX) - 5.25f) / .75f);
            if (world.CourierX < 0) yaw -= MathF.PI * transfer;
        }
        var actor = new BoneFrame(new(world.CourierX, 0, world.CourierZ), Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        // One gait cycle per cell. Using distance rather than absolute time preserves
        // phase when dispatching, pausing, moving a crate or restoring mid-stride.
        float phase = Phase(world);
        float step = world.Moving ? MathF.Sin(MathF.Tau * phase) : 0;
        float bounce = world.Moving ? gait.Bounce * (1 - step * step) : 0;
        float turn = world.Moving ? -gait.HeadSway * step : world.State == "Blocked" ? -gait.BlockedTurn : 0;
        var pelvis = new BoneFrame(new(0, .548f + bounce, 0), Quaternion.Identity);
        var chest = pelvis.Child(new(0, .259f, 0), Quaternion.Identity);
        var head = chest.Child(new(0, .443f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn));
        float loadY = pelvis.Position.Y + .115f;
        var parcel = new Vector3(0, loadY + (.864f - loadY) * transfer, .342f + .378f * transfer);

        Limbs Side(int sign)
        {
            // Stance cancels the root's horizontal advance. Only the swinging foot lifts.
            float t = (phase + (sign < 0 ? 0 : .5f)) % 1;
            float swing = Math.Clamp((t - .25f) * 2, 0, 1);
            float stride = world.Moving ? Smooth(swing) - t : 0;
            float lift = world.Moving && swing is > 0 and < 1 ? gait.FootLift * MathF.Sin(MathF.PI * swing) : 0;
            float lateral = sign * .128f;
            var ankle = new Vector3(lateral, Floor + AnkleHeight + lift, stride);
            if (world.Carrying && world.Moving && world.CourierX <= -5
                && world.CourierZ == 0 && MathF.Sin(world.Facing) > .99f)
            {
                // While turning away from pickup, pin the sole at the yaw of its
                // landing point. Rotating a stationary foot with the torso would slide it.
                float landing = world.CourierX + stride;
                float landingYaw = world.Facing - MathF.PI * Smooth((-landing - 5.25f) / .75f);
                var (sin, cos) = MathF.SinCos(landingYaw - yaw);
                var (forward, depth) = MathF.SinCos(world.Facing - yaw);
                ankle = new(lateral * cos + stride * forward, ankle.Y, stride * depth - lateral * sin);
            }
            var hip = pelvis.Point(new(lateral, 0, -.017f));
            var leg = Skeleton.Solve(hip, ankle, Vector3.UnitZ, Thigh, Shin);

            var shoulder = chest.Point(new(sign * .211f, .12f, .003f + .08f * transfer));
            var grip = parcel + new Vector3(sign * ParcelSize.X * .5f, .093f, -.13f * transfer);
            var palm = world.Carrying ? grip + Vector3.UnitX * (sign * GloveRadius)
                : pelvis.Point(new(sign * .312f, -.074f + .05f * MathF.Abs(step), .028f - gait.ArmSwing * step * sign));
            var bend = world.Carrying ? new Vector3(.43f * sign, -1, -.5f) : new Vector3(.46f * sign, -.5f, -1);
            var arm = Skeleton.Solve(shoulder, palm, bend, UpperArm, Forearm);
            return new(arm, leg, grip);
        }

        var motion = !world.Moving ? world.State : transfer > 0 ? world.CourierX < 0 ? "Pickup" : "Handoff"
            : world.Carrying ? "Carry" : "Return";
        return new(actor, yaw, pelvis, chest, head, turn, Side(-1), Side(1), parcel, world.Carrying, motion);
    }

    private static float Smooth(float value)
    {
        float t = Math.Clamp(value, 0, 1);
        return t * t * (3 - 2 * t);
    }

    public object Describe(long tick)
    {
        var root = Root;
        bool holding = Holding;
        float[] Point(Vector3 local)
        {
            var p = root.Point(local);
            return [p.X, p.Y, p.Z];
        }
        object Arm(Limbs limb) => new
        {
            shoulder = Point(limb.Arm.Root), elbow = Point(limb.Arm.Joint), hand = Point(limb.Arm.Tip),
            grip = holding ? Point(limb.Grip) : null, contact = holding && limb.TouchingParcel, limited = limb.Arm.Limited
        };
        object Leg(Limbs limb) => new
        {
            hip = Point(limb.Leg.Root), knee = Point(limb.Leg.Joint), ankle = Point(limb.Leg.Tip),
            sole = Point(limb.Sole), planted = limb.Planted, limited = limb.Leg.Limited
        };
        return new
        {
            tick, motion = Motion, yaw = Yaw, pelvis = Point(Pelvis.Position), chest = Point(Chest.Position),
            head = Point(Head.Position), headYaw = Yaw + HeadTurn,
            arms = new { left = Arm(Left), right = Arm(Right) },
            legs = new { left = Leg(Left), right = Leg(Right) },
            parcel = holding ? Point(ParcelBottom + Vector3.UnitY * ParcelSize.Y * .5f) : null
        };
    }
}

internal readonly record struct Limbs(TwoBoneChain Arm, TwoBoneChain Leg, Vector3 Grip)
{
    public Vector3 Sole => Leg.Tip - Vector3.UnitY * CourierPose.AnkleHeight;
    public bool Planted => MathF.Abs(Sole.Y - CourierPose.Floor) < .0001f;
    public bool TouchingParcel => MathF.Abs(Vector3.Distance(Grip, Arm.Tip) - CourierPose.GloveRadius) < .0001f;
}
