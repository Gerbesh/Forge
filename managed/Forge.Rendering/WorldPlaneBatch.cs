using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

/// <summary>Reusable painter-ordered planes for a single camera. Stable keys match
/// UV corners across submissions, independently of sorting or a raster resize.
/// Start after Submit, then pass Quads to Present or PresentScaled.</summary>
public sealed class WorldPlaneBatch
{
    readonly record struct Pose(Vector4 Centre, Vector3 Across, Vector3 Down);

    Dictionary<ulong, Pose> previous = new(), current = new();
    readonly List<OverlayQuad> records = new();
    ulong token;
    bool started, overlays;

    /// <summary>Valid until the next mutation. Pass the entire span, including
    /// any auxiliary records. The native limit is 65,536 records.</summary>
    public ReadOnlySpan<OverlayQuad> Quads => CollectionsMarshal.AsSpan(records);

    /// <summary>At least one continuous plane moved independently of the camera.
    /// Can be passed as animated to ScaledReconstruction.SetWindowFrame.</summary>
    public bool Animated { get; private set; }

    /// <summary>One call per submitted scene. Skips, cuts and disabled motion
    /// tracking invalidate old geometry. Do not advance on generated frames.</summary>
    public void Begin(FrameRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        var frame = renderer.DisplayHistory;
        if (frame.Token != 0 && frame.Token == token)
            throw new InvalidOperationException("This submission already has a plane batch");
        (previous, current) = (current, previous);
        if (token == 0 || frame.Previous != token) previous.Clear();
        current.Clear();
        records.Clear();
        token = frame.Token;
        Animated = overlays = false;
        started = true;
    }

    /// <summary>Append a regular record. Put post-reconstruction overlays last.
    /// To ignore an object's jump, add it untracked for one frame.</summary>
    public void Add(in OverlayQuad plane)
    {
        bool early = plane.Centre.W < 0 && plane.Down.W is >= -4 and <= -1;
        CheckOrder(early);
        overlays |= !early;
        records.Add(plane);
    }

    void CheckOrder(bool early)
    {
        if (!started) throw new InvalidOperationException("Call Begin after submitting the scene");
        if (early && overlays)
            throw new InvalidOperationException("Put reconstructed planes before ordinary overlays");
    }

    /// <summary>Track the full pose of an unmarked world plane, including rotation,
    /// shear and changes in scale. Keep the same key and UV orientation on each
    /// frame. Transparent pixels below the threshold keep background motion.
    /// All four application shader arguments remain available.</summary>
    public void Track(ulong key, in OverlayQuad plane, float opacityThreshold = .5f, float reactivity = 0)
    {
        CheckOrder(true);
        static Vector3 XYZ(Vector4 value) => new(value.X, value.Y, value.Z);
        static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
        var pose = new Pose(plane.Centre, XYZ(plane.Across), XYZ(plane.Down));
        if (plane.Down.W != 0 || !float.IsFinite(plane.Centre.W) || !Finite(XYZ(pose.Centre)) ||
            !Finite(pose.Across) || !Finite(pose.Down))
            throw new ArgumentException("Expected an unmarked world plane with finite geometry", nameof(plane));
        if (!(opacityThreshold >= 0 && opacityThreshold <= 1))
            throw new ArgumentOutOfRangeException(nameof(opacityThreshold));
        var marked = plane.BeforeReconstruction(reactivity);
        if (!current.TryAdd(key, pose))
            throw new ArgumentException("Duplicate world plane key in this submission", nameof(key));

        if (!previous.TryGetValue(key, out var old) || old.Centre.W != pose.Centre.W)
        {
            records.Add(marked);
            return;
        }
        Animated |= old != pose;
        if (old.Across == pose.Across && old.Down == pose.Down && plane.D == default)
        {
            records.Add(plane.TrackTranslation(XYZ(old.Centre), opacityThreshold, reactivity));
            return;
        }
        // The second record has zero extent in clip space. It carries the
        // previous basis without changing the stride or consuming colour D.
        records.Add(plane with { Down = new(pose.Down, -5 - reactivity) });
        records.Add(new(default, default, new(0, 0, 0, -7),
            new(XYZ(old.Centre), opacityThreshold), new(old.Across, 0), new(old.Down, 0)));
    }
}
