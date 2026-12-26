using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

/// <summary>RGBA8 world-space normal and sun visibility. All zero is a clear pixel,
/// even when object ID zero is used for real geometry.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public readonly record struct NormalVisibility(byte X, byte Y, byte Z, byte Alpha)
{
    public bool Covered => (X | Y | Z | Alpha) != 0;
    public bool Unlit => Covered && Alpha == 0;
    public Vector3 Normal => new Vector3(X, Y, Z) * (2f / 255) - Vector3.One;
    public float? SunVisibility => Alpha == 0 ? null : Math.Clamp((Alpha - 128) / 127f, 0, 1);
}

/// <summary>RGBA16F. RGB is incident diffuse light after exposure. Peak is the
/// largest linear material channel before highlight compression, AO and post effects.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public readonly record struct DiffusePeak(Half Red, Half Green, Half Blue, Half Peak)
{
    public Vector3 Diffuse => new((float)Red, (float)Green, (float)Blue);
}
