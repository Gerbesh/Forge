using System.Runtime.InteropServices;

namespace Forge;

/// <summary>Milliseconds on the GPU. Retained world and skipped passes are -1.
/// Screen includes upscaling, decals and HUD. Paired presents sum the two
/// compositions, excluding the gap between them. It excludes the optional screen
/// filter, window blit and display wait.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct DirectTiming(
    double World, double Shadow, double Geometry, double Composite, double BloomExtract,
    double BloomHorizontal, double BloomVertical, double Focus, double Lighting, double Screen);

/// <summary>Detailed GPU times in milliseconds. Planes, Reconstruction and
/// Composition sum to DirectTiming.Screen. Postprocess measures the optional
/// screen filter and canvas separately. A pair includes both compositions
/// without the gap between presents. All fields are -1 when unavailable.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ScreenTiming(
    double Planes, double Reconstruction, double Composition, double Postprocess)
{
    public bool Available => Planes>=0;
}

public sealed partial class FrameRenderer
{
    [DllImport("forge_renderer")] static extern int forge_renderer_request_timing(ulong ticket, out uint accepted);
    [DllImport("forge_renderer")] static extern int forge_renderer_poll_timing(out ulong ticket, out DirectTiming times);

    [DllImport("forge_renderer")] static extern int forge_renderer_poll_timing_v2(out ulong ticket,
        out DirectTiming times, out double cullMilliseconds);

    [DllImport("forge_renderer")] static extern int forge_renderer_poll_timing_v4(out ulong ticket,
        out DirectTiming times, nint cull, nint particles, out ScreenTiming screen);

    /// <summary>Consume a timing ticket once. If only pass-level queries are
    /// available, the aggregate is still returned and screen.Available is false.</summary>
    public static bool TryReadScreenTiming(out ulong ticket, out DirectTiming timing, out ScreenTiming screen)
    {
        CheckWindow(forge_renderer_poll_timing_v4(out ticket, out timing, 0, 0, out screen));
        return ticket != 0;
    }

    /// <summary>As for TryReadTiming, with separate culling time, -1 if skipped.</summary>
    public static bool TryReadTiming(out ulong ticket, out DirectTiming timing, out double cullMilliseconds)
    {
        CheckWindow(forge_renderer_poll_timing_v2(out ticket, out timing, out cullMilliseconds));
        return ticket != 0;
    }

    /// <summary>Call after Submit, before Present. Returns false if GPU timestamps
    /// are unsupported or the device has an outstanding sample. A new Submit
    /// cancels a request that has not reached Present.</summary>
    public bool TryRequestTiming(ulong ticket)
    {
        if (ticket == 0) throw new ArgumentOutOfRangeException(nameof(ticket));
        if (!onGpu || PresentedWidth != 0) throw new InvalidOperationException("Request timing between Submit and Present");
        CheckWindow(forge_renderer_request_timing(ticket, out var accepted));
        return accepted != 0;
    }

    /// <summary>Collect a completed sample once, without waiting for the GPU.</summary>
    public static bool TryReadTiming(out ulong ticket, out DirectTiming timing)
    {
        CheckWindow(forge_renderer_poll_timing(out ticket, out timing));
        return ticket != 0;
    }
}
