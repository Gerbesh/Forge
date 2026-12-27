using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

/// <summary>Driver data for the last application frame. Presented is the SDK's
/// per-frame multiplier, not a count of physical display refreshes.</summary>
public readonly record struct StreamlineReport(uint Status, uint Presented, uint MaximumGenerated,
    uint MinimumDimension, bool SupportsVSync);

public sealed partial class FrameRenderer
{
    ulong previousMotionToken;

    // The ray inputs and the Streamline scene must use the same camera. The
    // display pass also needs the exact projection, including during DRS.
    internal Matrix4x4? GuidedProjection(Matrix4x4 view)
    {
        if (Dx12Effect.Record==0 || !Dx12Effect.RayGuides) return null;
        if (submittedRayCamera.View!=view)
            throw new ArgumentException("Use the submitted RayCamera view.",nameof(view));
        return submittedRayCamera.Projection;
    }

    internal (ulong Token, ulong Previous, Matrix4x4 Clip, bool Reverse) DisplayHistory =>
        (motionToken, submittedTemporal.Current==0 ? previousMotionToken : submittedTemporal.Previous,
            projection, lastReversedZ);

    /// <summary>Set to zero to defer the viewport HUD to the external DX12 presenter,
    /// or to a positive count to include trailing screen sprites and projected
    /// labels below it. Reconstruction planes must stay in the scene. With a
    /// post-filter only its sharp foreground can be moved (zero).
    /// Null keeps legacy composition. Consumed on entry to native presentation.
    /// Clear on cancellation. Capture and CaptureCanvas omit the deferred layer.</summary>
    public int? NextDisplayUiQuads { get; set; }

    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_present_display(WindowFrame* frame, int width, int height,
        ulong revision, byte* code, int codeLength, byte* front, void* parameters,
        TemporalFrame* temporal, NativePass* effect, uint waitMicros, Canvas* canvas,
        PresentationObserver* observer, PresentationTiming* timing, uint uiQuads);

    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_display_dx12(ulong token, byte* overlay, int width, int height,
        nint display, nint context);

    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_display_capture(ulong token, byte* rgba, int width, int height);

    /// <summary>Read the composed application frame in RGBA, including its UI.
    /// Frames generated inside the driver are not accessible through this API.</summary>
    public unsafe void CaptureDisplay(int width, int height, Span<byte> rgba)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || rgba.Length != width * height * 4)
            throw new ArgumentException("Expected full-window RGBA8 output.");
        fixed (byte* ptr = rgba)
            CheckWindow(forge_renderer_display_capture(motionToken, ptr, width, height));
    }

    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_display_layers(ulong token, byte* scene, byte* ui, int width, int height);

    /// <summary>Synchronous diagnostics for the two full-size RGBA8 images sent
    /// to the external presenter. UI includes any final overlay and is premultiplied.</summary>
    public unsafe void CaptureDisplayLayers(int width, int height, Span<byte> scene, Span<byte> ui)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (width is < 1 or > 8192 || height is < 1 or > 8192 ||
            scene.Length != width * height * 4 || ui.Length != scene.Length || scene.Overlaps(ui))
            throw new ArgumentException("Expected separate full-window RGBA8 scene and UI buffers.");
        fixed (byte* a = scene)
        fixed (byte* b = ui)
            CheckWindow(forge_renderer_display_layers(motionToken, a, b, width, height));
    }

    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_display_geometry(ulong token, float* depth, Half* flow, int width, int height);

    /// <summary>Synchronously read external presenter inputs at display resolution.
    /// One device depth and two halves of unjittered motion (previous UV minus current)
    /// per pixel. For diagnostics only, before submitting the next scene.</summary>
    public unsafe void CaptureDisplayGeometry(int width, int height, Span<float> depth, Span<Half> flow)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || depth.Length != width * height ||
            flow.Length != width * height * 2 || MemoryMarshal.AsBytes(depth).Overlaps(MemoryMarshal.AsBytes(flow)))
            throw new ArgumentException("Expected separate full-window depth and motion buffers.");
        fixed (float* z = depth)
        fixed (Half* v = flow)
            CheckWindow(forge_renderer_display_geometry(motionToken, z, v, width, height));
    }

    internal unsafe void DisplayDx12(int width, int height, ReadOnlySpan<byte> overlay, nint display, nint context)
    {
        if (!onGpu || PresentedWidth == 0 || motionToken == 0 || (PresentedTemporal && submittedTemporal.Current != motionToken))
            throw new InvalidOperationException("Resolve a tracked frame offscreen before display.");
        if (width is < 1 or > 8192 || height is < 1 or > 8192 ||
            (!overlay.IsEmpty && overlay.Length != width * height * 4))
            throw new ArgumentException("Expected full-window premultiplied BGRA8 UI.");
        fixed (byte* ptr = overlay)
            CheckWindow(forge_renderer_display_dx12(motionToken, ptr, width, height, display, context));
    }
}

/// <summary>One opt-in Streamline DX12 flip chain. Start before creating the
/// graphics device. Use on the presentation thread and dispose before window
/// or renderer teardown. Owns Reflex, do not use a separate Reflex session.</summary>
public sealed unsafe class StreamlineSession : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Camera
    {
        public Matrix4x4 Projection, Inverse, ToPrevious, ToCurrent, CameraToWorld;
        public float Near, Far, Fov, Aspect, JitterX, JitterY;
        public uint Reverse, Ortho, Reset, Generated, Sync;
    }

    struct Stats { public uint Status, Presented, Maximum, Minimum, Vsync; }

    [DllImport("forge_renderer", EntryPoint="forge_renderer_visit_dx12")]
    static extern int Visit(delegate* unmanaged[Cdecl]<nint*,nint,void> callback, nint* result);

    [UnmanagedCallersOnly(CallConvs=[typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    static void Retain(nint* result, nint device)
    {
        Marshal.AddRef(device);
        *result = device;
    }

    readonly delegate* unmanaged[Cdecl]<nint,void> stop;
    readonly delegate* unmanaged[Cdecl]<nint,nint,nint,uint,int> attach;
    readonly delegate* unmanaged[Cdecl]<nint,int> begin, render, pause;
    readonly delegate* unmanaged[Cdecl]<nint,Camera*,void> setCamera;
    readonly delegate* unmanaged[Cdecl]<nint,Camera*,uint,void> setCameraV2;
    readonly delegate* unmanaged[Cdecl]<nint,Stats*,void> report;
    readonly delegate* unmanaged[Cdecl]<nint,uint> pressure;
    readonly delegate* unmanaged[Cdecl]<nint> error;
    readonly nint display, scene, windowSwitch, cancel;
    nint activeWindow;
    readonly ReconstructionModules modules;
    ScaledReconstruction? scaled;
    FrameRenderer? scaledRenderer;
    readonly int thread = Environment.CurrentManagedThreadId;
    nint module, session;
    enum Phase { Started, Ready, Simulating, Rendering, Failed }
    Phase phase;
    Matrix4x4 prior;
    ulong previous;

    public StreamlineReport Last { get; private set; }

    /// <summary>Generation is suspended for the next presentation due to a
    /// VRAM warning. Keep presenting source frames to allow automatic recovery.</summary>
    public bool GenerationSuspended { get; private set; }

    /// <summary>Number of extra frames requested per source frame when enabled.
    /// Must be within the device limit returned by Attach.</summary>
    public uint GeneratedFrames { get; set; } = 1;
    public bool VSync { get; set; }

    /// <summary>Keep generation resources while an enabled feature is temporarily
    /// idle, e.g. for still frames. Set false on user opt-out. Pause, window
    /// release, resize and disposal also release them. Older modules ignore this.</summary>
    public bool RetainGenerationResources { get; set; }

    /// <summary>Load a trusted local ForgeStreamline module and the signed
    /// release runtime alongside it. Each application needs its own project ID.</summary>
    public StreamlineSession(string path, Guid project)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Streamline requires Windows x64.");
        if (project == Guid.Empty) throw new ArgumentException("Missing project ID.", nameof(project));
        path = Path.GetFullPath(path);
        modules = new(path,project);
        module = NativeLibrary.Load(path);
        try
        {
            nint Get(string name) => NativeLibrary.GetExport(module, "forge_streamline_" + name);
            if (((delegate* unmanaged[Cdecl]<uint>)Get("version"))() != 1)
                throw new NotSupportedException("Unsupported Streamline adapter version.");
            var start = (delegate* unmanaged[Cdecl]<char*,byte*,nint>)Get("start");
            stop = (delegate* unmanaged[Cdecl]<nint,void>)Get("stop");
            attach = (delegate* unmanaged[Cdecl]<nint,nint,nint,uint,int>)Get("attach");
            begin = (delegate* unmanaged[Cdecl]<nint,int>)Get("begin");
            render = (delegate* unmanaged[Cdecl]<nint,int>)Get("render");
            pause = (delegate* unmanaged[Cdecl]<nint,int>)Get("pause");
            setCamera = (delegate* unmanaged[Cdecl]<nint,Camera*,void>)Get("camera");
            if (NativeLibrary.TryGetExport(module, "forge_streamline_camera_v2", out var cameraV2))
                setCameraV2 = (delegate* unmanaged[Cdecl]<nint,Camera*,uint,void>)cameraV2;
            report = (delegate* unmanaged[Cdecl]<nint,Stats*,void>)Get("report");
            if (NativeLibrary.TryGetExport(module, "forge_streamline_pressure", out var memory))
                pressure = (delegate* unmanaged[Cdecl]<nint,uint>)memory;
            error = (delegate* unmanaged[Cdecl]<nint>)Get("error");
            display = Get("present");
            NativeLibrary.TryGetExport(module, "forge_streamline_scene", out scene);
            NativeLibrary.TryGetExport(module, "forge_streamline_window", out windowSwitch);
            NativeLibrary.TryGetExport(module, "forge_streamline_cancel", out cancel);
            fixed (char* folder = Path.GetDirectoryName(path))
            fixed (byte* id = System.Text.Encoding.ASCII.GetBytes(project.ToString("D") + "\0"))
                session = start(folder, id);
            if (session == 0) Check(1);
        }
        catch
        {
            NativeLibrary.Free(module);
            throw;
        }
    }

    void Require(Phase expected)
    {
        ObjectDisposedException.ThrowIf(module == 0, this);
        if (thread != Environment.CurrentManagedThreadId || phase != expected)
            throw new InvalidOperationException($"Expected {expected} on the presentation thread.");
    }

    void Check(int result)
    {
        if (result == 0) return;
        phase = Phase.Failed;
        throw new InvalidOperationException(Marshal.PtrToStringUTF8(error()));
    }

    void ReadState()
    {
        Stats stats = default;
        report(session, &stats);
        GenerationSuspended = pressure != null && pressure(session) > 0;
        Last = new(stats.Status, stats.Presented, stats.Maximum, stats.Minimum, stats.Vsync != 0);
    }

    /// <summary>Call once after FrameRenderer.Prepare, before presenting to this HWND.</summary>
    public void Attach(nint window, uint minimumIntervalUs = 0)
    {
        Require(Phase.Started);
        nint device = 0;
        if (Visit(&Retain, &device) != 0 || device == 0)
            throw new InvalidOperationException("Prepare a DX12 renderer before attaching Streamline.");
        try { Check(attach(session, device, window, minimumIntervalUs)); }
        finally { Marshal.Release(device); }
        activeWindow = window;
        ReadState();
        phase = Phase.Ready;
    }

    /// <summary>Create one host-scaled view on this attached session. It uses
    /// the same Streamline module, project and thread as display. Call Begin
    /// after BeginRender, then PrepareScene after submitting a DLSS frame.
    /// Disposing the session also closes its view before unloading the module.</summary>
    public ScaledReconstruction CreateScaledReconstruction(FrameRenderer renderer)
    {
        Require(Phase.Ready);
        ArgumentNullException.ThrowIfNull(renderer);
        if (scene == 0) throw new NotSupportedException("This Streamline build lacks scene reconstruction.");
        if (scaled != null) throw new InvalidOperationException("Dispose the previous scaled view first.");
        scaled = new(renderer, modules, this);
        scaledRenderer = renderer;
        return scaled;
    }

    internal void CheckScaled(FrameRenderer renderer)
    {
        Require(Phase.Rendering);
        if (scaledRenderer != null && renderer != scaledRenderer)
            throw new InvalidOperationException("Use the renderer bound to this Streamline session.");
    }

    internal void ReleaseScaled(ScaledReconstruction view)
    {
        Require(phase);
        if (scaled != view) throw new InvalidOperationException("Unexpected scaled view.");
        scaled = null;
        scaledRenderer = null;
    }

    /// <summary>True when the module supports releasing or replacing its HWND
    /// without shutting down the session.</summary>
    public bool CanSwitchWindow => windowSwitch != 0 && cancel != 0;

    /// <summary>Abandon a frame if the game drops its view during simulation
    /// or rendering. Ends the open Reflex interval without a Present. Requires
    /// CanSwitchWindow. Does not release the HWND or undo submitted GPU work.</summary>
    public void CancelFrame()
    {
        Require(phase);
        if (phase is not (Phase.Simulating or Phase.Rendering))
            throw new InvalidOperationException("No Streamline frame to cancel.");
        if (!CanSwitchWindow) throw new NotSupportedException("Update the Streamline adapter to cancel a frame.");
        Check(((delegate* unmanaged[Cdecl]<nint,uint,int>)cancel)(session, phase == Phase.Rendering ? 1u : 0u));
        phase = Phase.Ready;
        previous = 0;
        scaledRenderer?.ResetMotionHistory();
    }

    /// <summary>Between frames, pass zero to release the flip chain for a
    /// different presenter or before destroying its HWND. Pass a live HWND
    /// to resume. Keep the same device and thread. The next frame starts
    /// a new camera history. Pause alone retains the flip chain.</summary>
    public void SetWindow(nint window)
    {
        Require(Phase.Ready);
        if (!CanSwitchWindow) throw new NotSupportedException("Update the Streamline adapter to switch windows.");
        if (window == activeWindow) return;
        Check(((delegate* unmanaged[Cdecl]<nint,nint,int>)windowSwitch)(session, window));
        activeWindow = window;
        previous = 0;
        scaledRenderer?.ResetMotionHistory();
    }

    public void BeginFrame()
    {
        Require(Phase.Ready);
        if (activeWindow == 0) throw new InvalidOperationException("Set a display window before beginning a frame.");
        Check(begin(session));
        phase = Phase.Simulating;
    }

    public void BeginRender()
    {
        Require(Phase.Simulating);
        Check(render(session));
        phase = Phase.Rendering;
    }

    Camera MakeCamera(FrameRenderer renderer, Matrix4x4 view, float near, float far, int width, int height)
    {
        var (_, history, clip, reverse) = renderer.DisplayHistory;
        if (!(near > 0 && far > near && float.IsFinite(far)) ||
            !Matrix4x4.Invert(view, out var camera) || !Matrix4x4.Invert(clip, out var inverseClip))
            throw new ArgumentException("Invalid camera.");
        var projection = renderer.GuidedProjection(view) ?? camera * clip;
        bool reset = previous == 0 || history != previous;
        var toPrev = reset ? Matrix4x4.Identity : inverseClip * prior;
        if (!Matrix4x4.Invert(projection, out var inverse) || !Matrix4x4.Invert(toPrev, out var toCurrent))
            throw new ArgumentException("Singular camera projection.");
        bool ortho = MathF.Abs(projection.M44 - 1) < .001f;
        var offset = renderer.SampleOffset;
        return new Camera() {
            Projection = projection, Inverse = inverse, CameraToWorld = camera,
            ToPrevious = toPrev, ToCurrent = toCurrent, Near = near, Far = far,
            Fov = ortho ? MathF.PI / 2 : 2 * MathF.Atan(1 / projection.M22),
            Aspect = (float)width / height,
            JitterX = offset.X * width / renderer.Width,
            JitterY = offset.Y * height / renderer.Height,
            Reverse = reverse ? 1u : 0u, Ortho = ortho ? 1u : 0u,
            Reset = reset ? 1u : 0u, Sync = VSync ? 1u : 0
        };
    }

    /// <summary>Optional generation policy for a temporal view. Call after Submit
    /// and before offscreen resolve. Requires motion and a matching previously
    /// displayed frame. Set animated for extra world layers with their own motion.</summary>
    public bool HasInterpolationMotion(FrameRenderer renderer, bool animated=false)
    {
        CheckScaled(renderer);
        return previous != 0 && renderer.DisplayHistory.Previous == previous &&
            renderer.InterpolationMotion(animated);
    }

    /// <summary>Supply scene-resolution constants for Streamline DLSS, DLAA or Ray Reconstruction
    /// recorder after Submit and before the offscreen resolve. The display
    /// pass uses its own grid and the same frame token.</summary>
    public void PrepareScene(FrameRenderer renderer, Matrix4x4 view, float near, float far)
    {
        CheckScaled(renderer);
        if (scene == 0) throw new NotSupportedException("This Streamline build lacks scene reconstruction.");
        var token = renderer.DisplayHistory.Token;
        if (token == 0 || !renderer.TemporalReconstruction)
            throw new InvalidOperationException("Submit a tracked temporal frame first.");
        var data = MakeCamera(renderer, view, near, far, renderer.Width, renderer.Height);
        ((delegate* unmanaged[Cdecl]<nint,Camera*,ulong,void>)scene)(session, &data, token);
    }

    /// <summary>Pass the view matrix used for Submit. Resolve with HWND 0
    /// and keep the last UI layer separate so generated frames retain it.
    /// The full-window overlay goes over any deferred viewport UI.</summary>
    public void Present(FrameRenderer renderer, int width, int height, Matrix4x4 view,
        float near, float far, bool enabled, ReadOnlySpan<byte> overlay = default)
    {
        CheckScaled(renderer);
        if (enabled && (GeneratedFrames == 0 || GeneratedFrames > Last.MaximumGenerated))
            throw new ArgumentOutOfRangeException(nameof(GeneratedFrames));
        if (enabled && VSync && !Last.SupportsVSync)
            throw new NotSupportedException("VSync is unavailable with DLSS Frame Generation.");
        var (token, _, clip, _) = renderer.DisplayHistory;
        var data = MakeCamera(renderer, view, near, far, renderer.PresentedWidth, renderer.PresentedHeight);
        data.Generated = enabled ? GeneratedFrames : 0;
        if (setCameraV2 != null) setCameraV2(session, &data, RetainGenerationResources ? 1u : 0u);
        else setCamera(session, &data);
        try { renderer.DisplayDx12(width, height, overlay, display, session); }
        catch (InvalidOperationException e)
        {
            phase = Phase.Failed;
            var detail = Marshal.PtrToStringUTF8(error());
            if (!string.IsNullOrEmpty(detail)) throw new InvalidOperationException(detail, e);
            throw;
        }
        ReadState();
        previous = token;
        prior = clip;
        phase = Phase.Ready;
    }

    public void Pause()
    {
        Require(Phase.Ready);
        Check(pause(session));
        previous = 0;
    }

    public void Dispose()
    {
        if (module == 0) return;
        Require(phase);
        scaled?.Dispose();
        stop(session);
        NativeLibrary.Free(module);
        module = session = 0;
    }
}
