using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

[Flags]
public enum ParticleFlags : uint
{
    None=0,
    /// <summary>Start a new generation of each slot every Lifetime seconds.</summary>
    Loop=1,
    /// <summary>Emit light without attenuating the scene behind it.</summary>
    Additive=2,
    /// <summary>Stop at FloorY or bounce once according to Restitution.</summary>
    Floor=4
}

/// <summary>Analytic ballistic emitter. Supply elapsed simulation seconds in Age on
/// each draw. Everything else is in world units, seconds and linear RGBA.
/// A negative Age schedules a future emission. Slots draw in array order.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ParticleEmitter
{
    public Vector3 Origin { get; init; }
    public float Age { get; init; }
    /// <summary>Half extents of the spawn box, zero for a point source.</summary>
    public Vector3 HalfSize { get; init; }
    public float Lifetime { get; init; } = 1;
    public Vector3 Velocity { get; init; }
    /// <summary>Random velocity variation in [-Spread,Spread] on each axis.</summary>
    public float Spread { get; init; }
    public Vector3 Acceleration { get; init; }
    public float StartRadius { get; init; } = .1f;
    public Vector4 StartColor { get; init; } = Vector4.One;
    public Vector4 EndColor { get; init; }
    public float EndRadius { get; init; }
    /// <summary>Zero for a burst. Set to Lifetime for an evenly spaced stream.</summary>
    public float ReleaseDuration { get; init; }
    public float StreakSeconds { get; init; }
    public float FloorY { get; init; }
    public uint Count { get; init; } = 1;
    public uint Seed { get; init; }
    public ParticleFlags Flags { get; init; }
    public float Restitution { get; init; }

    public ParticleEmitter() { }
}

[StructLayout(LayoutKind.Sequential)]
public readonly record struct ParticleTiming(double Update, double Draw);

public sealed partial class FrameRenderer
{
    public const int MaxParticleEmitters = 64;
    public const int MaxParticles = 1 << 20;
    /// <summary>3D color only. Empty by default. Particles test opaque depth
    /// but leave picking, depth, normals, lighting diagnostics and motion intact.</summary>
    public ReadOnlyMemory<ParticleEmitter> ParticleEmitters { get; set; }

    [DllImport("forge_renderer")] static extern int forge_renderer_poll_timing_v3(out ulong ticket,
        out DirectTiming times, out double cullMilliseconds, out ParticleTiming particles);

    /// <summary>Collect a completed direct sample including emitter evaluation
    /// and particle drawing in milliseconds. Skipped passes report -1.</summary>
    public static bool TryReadTiming(out ulong ticket, out DirectTiming timing,
        out double cullMilliseconds, out ParticleTiming particles)
    {
        CheckWindow(forge_renderer_poll_timing_v3(out ticket, out timing, out cullMilliseconds, out particles));
        return ticket != 0;
    }
}
