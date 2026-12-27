using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

public enum GraphicsBackend : uint { None, Dx12, Vulkan, Metal, Other }

/// <summary>Optional inline directional shadow queries. Off retains conventional shadows.</summary>
public enum RayShadowMode : uint { Off, Hard = 8, Soft = 16 }

/// <summary>Ambient visibility against shadow casters, in world units.
/// A zero radius or strength retains the screen-space contact pass.</summary>
public readonly record struct RayAmbientOcclusion(float Radius,float Strength=1)
{
    /// <summary>For cutaway views, keep hidden shadow proxies in the sun and lamp
    /// passes without darkening adjacent surfaces in the ambient pass.</summary>
    public bool ExcludeShadowOnly { get; init; }
    internal float SignedStrength => ExcludeShadowOnly && Strength>0 ? -Strength : Strength;
}

/// <summary>One diffuse bounce from opaque visible surfaces. Zero world-space
/// radius or zero strength disables it. Strength is a gain from zero to one.</summary>
public readonly record struct RayIndirectLighting(float Radius,float Strength=1);

/// <summary>Reflective coating for a visible object ID, after resolving transforms and
/// optional shadow flags. Reflectance in (0,1], roughness in [0,1], range in world
/// units (zero means unlimited). The visible surface keeps its own ID and depth.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Reflector(uint Id, float Reflectance, float Roughness=0, float Range=0);

/// <summary>Diagnostic modes bypass color grading, bloom and depth of field.</summary>
public enum FrameView : byte { Color, Normals, Depth, AmbientOcclusion, Lighting }

/// <summary>Stable GPU timer IDs, independent of pass execution order.</summary>
public enum RenderPass : uint
{
    Shadow = 0, Geometry = 1, Composite = 2, BloomExtract = 3,
    BloomHorizontal = 4, BloomVertical = 5, Focus = 6, Lighting = 7, Cull = 8,
    ParticleUpdate = 9, ParticleDraw = 10
}

public enum CullingState : uint { Disabled, Unsupported, NoImmutableGeometry, Retained, Active }

/// <summary>Ordered static draw commands. Vertex counts exclude streamed geometry
/// and are -1 when unavailable, including for direct presentation.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct VisibilityStats(CullingState State, uint Clusters,
    int CameraVertices, int ShadowVertices);

/// <summary>World-space position and radius, linear RGB and nonnegative brightness.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct PointLight(Vector3 Position, float Range, Vector3 Color, float Energy);

/// <summary>Rigid or uniformly scaled model matrix and resolved object ID.
/// A negative red component leaves the original vertex colors unchanged.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct RigidTransform(Matrix4x4 Model, Vector3 Tint, uint Id);

/// <summary>Signed focus limits along the view from the render origin, in world units.
/// Zero transition disables that side. The maximum disk radius is 32 physical pixels.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct DepthOfField(float NearLimit, float NearTransition,
    float FarLimit, float FarTransition, float Radius);

/// <summary>Filtering for linear, repeating material textures. Anisotropy
/// is the requested maximum, subject to adapter support.</summary>
public enum GradeTextureFilter : uint
{
    Linear = 0, Trilinear = 1, Anisotropic2 = 2, Anisotropic4 = 4,
    Anisotropic8 = 8, Anisotropic16 = 16
}

/// <summary>Offscreen wgpu surface for a native C# host. Calls and readbacks belong on one thread.
/// Returned pixel buffers are valid until Draw is called again. Pixel coordinates start at the top left.</summary>
public sealed partial class FrameRenderer
{
    [DllImport("forge_renderer")] static extern unsafe int forge_render_filtered_lighting(uint w, uint h,
        Vertex* v, uint count, float* camera, byte* pixels, uint* ids, float* depth,
        float* light, uint flags, byte* grade, uint gradeLength, float* originScale,
        float* sun, PointLight* lamps, uint lampCount,uint fixedCount,ulong revision,Vector4* parameters,
        uint texWidth, uint texHeight, byte* rgba, ulong textureRevision, RigidTransform* transforms, uint transformCount, DepthOfField* lens,
        DrawRange* ranges,uint rangeCount, NormalVisibility* normals, DiffusePeak* lightMap,MotionDescriptor* motion,
        ParticleEmitter* emitters, uint emitterCount, Reflector* materials, uint materialCount, float ambientRadius, float ambientStrength,
        float indirectRadius, float indirectStrength, GradeTextureFilter filter);
    [DllImport("forge_renderer")] static extern uint forge_renderer_ray_status();
    /// <summary>Query after Prepare or Draw on the shared device.</summary>
    public static bool SupportsRayShadows => (forge_renderer_ray_status() & 1) != 0;
    /// <summary>Device can produce the extra reflection targets. Check the
    /// reconstruction module separately before offering guided modes.</summary>
    public static bool SupportsRayGuides => (forge_renderer_ray_status() & 64) != 0;
    /// <summary>Effective mode on the shared device after a successful draw, including fallback.</summary>
    public static RayShadowMode ActiveRayShadows => (RayShadowMode)(forge_renderer_ray_status() & 24);
    /// <summary>True when the shared renderer activated the reflection pass on the last draw.</summary>
    public static bool ActiveRayReflections => (forge_renderer_ray_status() & 2) != 0;
    /// <summary>True when the last draw replaced screen-space contacts with ray ambient visibility.</summary>
    public static bool ActiveRayAmbient => (forge_renderer_ray_status() & 4) != 0;
    /// <summary>True when the last draw traced diffuse interreflection.</summary>
    public static bool ActiveRayIndirect => (forge_renderer_ray_status() & 32) != 0;
    /// <summary>True when the shared renderer traced local lights on the last draw.</summary>
    public static bool ActiveRayPointShadows => (forge_renderer_ray_status() & 2048) != 0;

    [DllImport("forge_renderer")] static extern IntPtr forge_renderer_info();
    [DllImport("forge_renderer")] static extern GraphicsBackend forge_renderer_backend();
    [DllImport("forge_renderer")] static extern IntPtr forge_renderer_error();
    [DllImport("forge_renderer")] static extern double forge_gpu_ms();
    [DllImport("forge_renderer")] static extern uint forge_renderer_reused_scene();
    [DllImport("forge_renderer")] static extern double forge_gpu_pass_ms(uint pass);
    [DllImport("forge_renderer")] static extern void forge_renderer_shutdown();

    [DllImport("forge_renderer")] static extern VisibilityStats forge_gpu_visibility();
    /// <summary>Visibility for the last render on the calling thread. Never waits for the GPU.</summary>
    public static VisibilityStats LastVisibility => forge_gpu_visibility();
    /// <summary>Shared adapter and backend after preparation or lazy initialization
    /// on any thread. Returns "Not initialized" before startup and after shutdown.</summary>
    public static string Device => Marshal.PtrToStringUTF8(forge_renderer_info()) ?? "";
    /// <summary>Actual device API, including after a fallback. None before preparation
    /// and after shutdown. Does not create a device or wait for a draw.</summary>
    public static GraphicsBackend Backend => forge_renderer_backend();
    public static double GpuMilliseconds => forge_gpu_ms();
    /// <summary>True when the last submission on this thread reused scene colour and depth.
    /// HUD and overlays are still composed on each presentation. No GPU synchronization.</summary>
    public static bool LastSceneReused => forge_renderer_reused_scene()!=0;
    /// <summary>Milliseconds on the GPU for the last Draw, or -1 for skipped or unavailable timers.</summary>
    public static double PassMilliseconds(RenderPass pass) => forge_gpu_pass_ms((uint)pass);
    /// <summary>Release the shared native device after the last surface has stopped drawing.</summary>
    public static void Shutdown() => ReconstructionSession.ShutdownDevice(forge_renderer_shutdown);

    const int MaxVertices = 6_000_000;
    Vertex[] buffer = [];
    int staticCount;
    static long nextRevision;
    ulong revision;
    Vector3 origin;
    float scale = 1;
    Matrix4x4 projection, inverse, lastCamera;
    bool canReplay, lastReversedZ;
    byte[] bgra = [];
    uint[] ids = [];
    float[] depth = [];
    bool readable;
    NormalVisibility[] normals = [];
    DiffusePeak[] lightMap = [];
    bool layersReadable;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Triangles { get; private set; }
    public ReadOnlySpan<byte> Pixels => onGpu ? default : bgra;
    public ReadOnlySpan<uint> Ids => readable ? ids : [];
    public ReadOnlySpan<float> Depth => readable ? depth : [];
    /// <summary>Request the next offscreen color Draw's diagnostic planes, including picking.
    /// Direct presentation never reads these planes. Spans expire on the next draw.</summary>
    public bool CaptureLayers { get; set; }
    public ReadOnlySpan<NormalVisibility> Normals => layersReadable ? normals : [];
    public ReadOnlySpan<DiffusePeak> LightMap => layersReadable ? lightMap : [];
    public float[] Lighting { get; } = [1,1,1,1,1,1,1,1];
    public bool Bloom { get; set; }
    /// <summary>Light the closest opaque surface in a separate pass. Forward shading is the default.</summary>
    public bool DeferredLighting { get; set; }
    /// <summary>Opt in to GPU frustum tests for immutable geometry in camera and shadow passes.
    /// Requires native indirect multi-draw. Other adapters keep the original draw path.</summary>
    public bool GpuCulling { get; set; }
    public FrameView View { get; set; }
    /// <summary>Opt in to the top two ID bits for shadow control. Set identical flags
    /// on all vertices of a triangle. Picking returns the low 30 bits. Disabled by
    /// default to preserve all 32 bits for existing callers.</summary>
    public bool UseShadowFlags { get; set; }
    /// <summary>Request hard (one ray) or soft (four rays) sun shadows. Active tracing implies
    /// deferred lighting. Unsupported devices retain raster shadows.</summary>
    public RayShadowMode RayShadows { get; set; }
    /// <summary>Opt-in ray traced diffuse sky visibility, including off-screen casters.</summary>
    public RayAmbientOcclusion RayAmbient { get; set; }
    /// <summary>Optional local diffuse illumination from one ray-traced bounce.</summary>
    public RayIndirectLighting RayIndirect { get; set; }
    /// <summary>One visibility ray per contributing point light on supported devices.
    /// Independent of the sun. Disabled by default.</summary>
    public bool RayPointShadows { get; set; }
    /// <summary>Optional one entry per light. False keeps the light but skips its shadow ray.
    /// Empty selects all lights. Ignored when RayPointShadows is off.</summary>
    public ReadOnlyMemory<bool> RayPointShadowMask { get; set; }
    /// <summary>Up to 64 distinct IDs for one-bounce ray reflections.
    /// Unsupported devices keep the ordinary material.</summary>
    public ReadOnlyMemory<Reflector> Reflectors { get; set; }
    /// <summary>Render directional shadows. Disable per frame for a fill light
    /// without changing cached vertex IDs or exposing shadow-only geometry.</summary>
    public bool DirectionalShadows { get; set; } = true;
    /// <summary>Use softened inverse-square attenuation in original world units.</summary>
    public bool InverseSquareLights { get; set; }
    /// <summary>Effective emitter radius in world units, quantized to 1/64.
    /// Only affects near-field inverse-square attenuation. Zero disables it.</summary>
    public float LightSourceRadius { get; set; }
    /// <summary>Use a reverse-Z view projection (near = 1, far = 0).
    /// Returned depth is in that same space. The default is forward Z.</summary>
    public bool ReversedZ { get; set; }
    /// <summary>Apply spatial edge smoothing to scene colour. Temporal
    /// submissions always skip this step to avoid filtering twice.</summary>
    public bool SpatialSmoothing { get; set; } = true;
    public const uint ShadowOnly = 0x80000000u;
    public const uint NoShadow = 0x40000000u;
    public const uint ObjectMask = 0x3fffffffu;
    public const uint TransformBase = 0x20000000u;
    public const int MaxTransforms = 65536;
    /// <summary>Vertices with IDs TransformBase + i use transform i in both
    /// passes. Keep this memory valid through any deferred picking request.</summary>
    public ReadOnlyMemory<RigidTransform> Transforms { get; set; }
    /// <summary>Direction from the surface towards the sun.</summary>
    public Vector3 SunDirection { get; set; } = new(-.56f, 1, .37f);
    public const int MaxLights = 128;
    public PointLight[] Lights { get; set; } = [];
    /// <summary>Per-frame scene.options.y value in the WGSL grade. Switching
    /// modes reuses the pipeline and all render targets.</summary>
    public byte GradeMode { get; set; }
    /// <summary>Optional post-grade lens. Leaves depth, object IDs and alpha untouched.</summary>
    public DepthOfField Lens { get; set; }
    /// <summary>Four finite values available in WGSL as scene.grade_parameters.</summary>
    public Vector4 GradeParameters { get; set; }
    byte[] texture = [];
    uint texWidth, texHeight;
    ulong textureRevision;
    GradeTextureFilter textureFilter;
    /// <summary>Reuse the source's current immutable lookup map when alternating views.
    /// Call again to adopt a subsequent replacement on the source.</summary>
    public void ShareGradeTexture(FrameRenderer source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (textureRevision == source.textureRevision) return;
        texture = source.texture;
        texWidth = source.texWidth;
        texHeight = source.texHeight;
        textureRevision = source.textureRevision;
        textureFilter = source.textureFilter;
        canReplay = false;
    }
    /// <summary>Copy a linear RGBA8 lookup map for textureSampleLevel(grade_texture,
    /// grade_sampler, uv, 0.) in the grade. The sampler uses linear filtering and repeat.
    /// Pass zero dimensions and an empty span to clear. scene.options.z indicates presence.</summary>
    public void SetGradeTexture(int width, int height, ReadOnlySpan<byte> rgba) =>
        SetGradeTexture(width,height,rgba,GradeTextureFilter.Linear);

    /// <summary>Build a mip chain on the GPU once per upload. Use textureSampleGrad
    /// with continuous UV gradients for surfaces. For packed data use textureLoad
    /// at level zero. RGBA are independent linear channels.</summary>
    public void SetGradeTexture(int width, int height, ReadOnlySpan<byte> rgba, GradeTextureFilter filter)
    {
        if (!Enum.IsDefined(filter)) throw new ArgumentOutOfRangeException(nameof(filter));
        if (width is < 0 or > 4096 || height is < 0 or > 4096 ||
            (width==0)!=(height==0) || rgba.Length!=width*height*4)
            throw new ArgumentException("Expected tightly packed RGBA8 up to 4096 per side");
        texture=rgba.ToArray();
        textureFilter=filter;
        texWidth=(uint)width;
        texHeight=(uint)height;
        textureRevision=(ulong)System.Threading.Interlocked.Increment(ref nextRevision);
        canReplay=false;
    }
    static byte[] MaterialBytes(string grade,string coverage)
    {
        if (grade.Contains('\0') || System.Text.Encoding.UTF8.GetByteCount(grade)>16384)
            throw new ArgumentOutOfRangeException(nameof(grade));
        if (coverage.Contains('\0') || System.Text.Encoding.UTF8.GetByteCount(coverage)>16384)
            throw new ArgumentOutOfRangeException(nameof(coverage));
        return System.Text.Encoding.UTF8.GetBytes(coverage.Length==0 ? grade : grade+"\0"+coverage);
    }
    string gradeSource = "", coverageSource = "";
    byte[] gradeBytes = [];
    /// <summary>Optional WGSL body for grade(rgb: vec3f, uv: vec2f) -> vec3f.
    /// Assign grade_alpha (default 1) to store a linear 0..1 mask alongside RGB.
    /// In lit scenes textureLoad(normals,q,0).w is zero for unlit pixels,
    /// or 0.5 + 0.5 * directional light visibility on shaded surfaces.
    /// Set to an empty string to restore the default compositor.</summary>
    public string Grade
    {
        get => gradeSource;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value == gradeSource) return;
            gradeBytes = MaterialBytes(value,coverageSource);
            gradeSource = value;
            canReplay = false;
        }
    }

    /// <summary>Optional WGSL body returning a 0..1 coating mask per reflective pixel.
    /// Inputs: id (u32), world and normal (vec3f), grade_texture and grade_sampler.
    /// Use scene.grade_parameters for dynamic values. Zero skips the reflection rays.
    /// An empty body coats the whole object. Reuse a constant body between frames.</summary>
    public string ReflectionCoverage
    {
        get => coverageSource;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value==coverageSource) return;
            gradeBytes=MaterialBytes(gradeSource,value);
            coverageSource=value;
            canReplay=false;
        }
    }

    /// <summary>Copy static triangles once. Choose a fixed origin and positive scale so the
    /// shadow-casting area fits inside a radius of 14 render units. Cameras, actors and picks
    /// use the original world coordinates even after normalization.</summary>
    public void SetScene(ReadOnlySpan<Vertex> vertices, Vector3 worldOrigin = default, float renderScale = 1)
    {
        Validate(vertices.Length);
        SetRenderSpace(worldOrigin,renderScale);
        ForgetParts();
        staticCount = vertices.Length;
        Ensure(staticCount);
        Copy(vertices, 0);
        revision = (ulong)System.Threading.Interlocked.Increment(ref nextRevision);
    }

    /// <summary>Copy disjoint triangle batches directly to the staging buffer.</summary>
    public void SetSceneParts(ReadOnlySpan<ReadOnlyMemory<Vertex>> parts, Vector3 worldOrigin = default, float renderScale = 1)
    {
        int count = 0;
        foreach (var part in parts)
        {
            Validate(part.Length);
            count = checked(count + part.Length);
        }
        Validate(count);
        SetRenderSpace(worldOrigin,renderScale);
        Ensure(count);
        ForgetParts();
        staticCount = 0;
        foreach (var part in parts)
        {
            Copy(part.Span,staticCount);
            staticCount += part.Length;
        }
        revision = (ulong)System.Threading.Interlocked.Increment(ref nextRevision);
    }

    /// <summary>Recenter the shadow region without uploading the scene again.</summary>
    public void SetRenderSpace(Vector3 worldOrigin, float renderScale)
    {
        if (!float.IsFinite(renderScale) || renderScale <= 0) throw new ArgumentOutOfRangeException(nameof(renderScale));
        if (!float.IsFinite(worldOrigin.LengthSquared())) throw new ArgumentException("Invalid world origin", nameof(worldOrigin));
        canReplay = false;
        origin = worldOrigin;
        scale = renderScale;
    }

    static void Validate(int count)
    {
        if (count < 0 || count > MaxVertices || count % 3 != 0)
            throw new ArgumentException("Expected up to two million triangles");
    }

    void Ensure(int count)
    {
        if (buffer.Length < count)
            Array.Resize(ref buffer, Math.Min(MaxVertices, count + Math.Max(4096, count / 8)));
    }

    void Copy(ReadOnlySpan<Vertex> vertices, int offset)
    {
        var target = buffer.AsSpan(offset, vertices.Length);
        vertices.CopyTo(target);
    }

    public void Draw(int width, int height, Shot camera, ReadOnlySpan<Vertex> dynamicVertices = default,
        bool picking = true)
    {
        if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || width * height > 16_777_216)
            throw new ArgumentOutOfRangeException(nameof(width), "Invalid surface dimensions");
        if (!(camera.Span > 0) || !float.IsFinite(camera.Span) ||
            Vector3.Cross(camera.Offset, Vector3.UnitY).LengthSquared() < 1e-12f)
            throw new ArgumentException("Invalid orthographic shot", nameof(camera));
        var focus = (camera.Focus - origin) * scale;
        var widthUnits = camera.Span * scale;
        var distance = Math.Max(50, camera.Offset.Length() * scale);
        var view = Matrix4x4.CreateLookAt(focus + Vector3.Normalize(camera.Offset) * distance, focus, Vector3.UnitY);
        var vp = view * Matrix4x4.CreateOrthographic(widthUnits, widthUnits * height / width, .1f, 2 * distance);
        var world = Matrix4x4.CreateTranslation(-origin) * Matrix4x4.CreateScale(scale) * vp;
        DrawFrame(width, height, world, vp, dynamicVertices, picking);
    }

    /// <summary>Render a custom world-space camera. Use System.Numerics row-vector
    /// convention, right-handed view, and zero-to-one depth for wgpu.</summary>
    public void Draw(int width, int height, Matrix4x4 viewProjection,
        ReadOnlySpan<Vertex> dynamicVertices = default, bool picking = true)
    {
        if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || width * height > 16_777_216)
            throw new ArgumentOutOfRangeException(nameof(width), "Invalid surface dimensions");
        var vp = Matrix4x4.CreateScale(1 / scale) * Matrix4x4.CreateTranslation(origin) * viewProjection;
        DrawFrame(width, height, viewProjection, vp, dynamicVertices, picking);
    }

    void DrawFrame(int width, int height, Matrix4x4 world, Matrix4x4 vp,
        ReadOnlySpan<Vertex> dynamicVertices, bool picking, bool direct = false)
    {
        int visible=checked((ranges.Count==0 ? staticCount : shown)+dynamicVertices.Length);
        Validate(visible);
        if(staticCount+dynamicVertices.Length>MaxVertices) CompactParts();
        int count=staticCount+dynamicVertices.Length;
        if (!Matrix4x4.Invert(world, out var inv) || !float.IsFinite(inv.GetDeterminant()))
            throw new ArgumentException("Singular camera", nameof(world));

        canReplay = false;
        Ensure(count);
        // Keep the centred camera for picking replays and CPU projection.
        var raster=vp;
        var sample=direct ? PrepareTemporal(width,height,ref raster,dynamicVertices) : default;
        Copy(dynamicVertices, staticCount);
        Rasterize(width, height, count, raster, picking, direct);
        if(direct && temporal)
        {
            sample.Current=motionToken;
            if(stableFrames<accumulationFrames)phase=(phase+1)%PhaseCount;
            // The first held frame still has a different previous projection.
            // Later misses mean other scene inputs changed or were too large.
            if(stableFrames>accumulationFrames && !LastSceneReused)stableFrames=0;
        }
        submittedTemporal=sample;
        Width = width;
        Height = height;
        lastCount = count;
        Triangles = visible / 3;
        projection = world;
        inverse = inv;
        lastCamera = vp;
        lastReversedZ = ReversedZ;
        canReplay = true;
    }

    /// <summary>For click-only hosts, pass picking:false to Draw and request the extra planes
    /// only on a click. Reuses the last camera and the exact vertex buffer without stepping the game.</summary>
    public void ReadPicking()
    {
        if (!canReplay) throw new InvalidOperationException("Draw the current scene before requesting picks");
        if (!readable || CaptureLayers && !layersReadable)
            Rasterize(Width, Height, lastCount, lastCamera, true,replay:true);
    }

    /// <summary>Save the last view and game observations in CLI capture format.
    /// Call on the rendering thread before modifying the scene or camera. Supply
    /// the composited native-resolution BGRA8 presentation for a direct submission.
    /// Geometry is replayed with the centred picking camera, including under TAA.</summary>
    public SavedFrame Archive(string project, string session, string branch, long tick,
        Func<uint, object?> observe, ReadOnlySpan<byte> finalBgra = default,
        ReadOnlySpan<byte> hud = default, FrameControl[]? ui = null, object? context = null)
    {
        if (!canReplay) throw new InvalidOperationException("No retained scene");
        if (finalBgra.IsEmpty)
        {
            if (onGpu) throw new InvalidOperationException("Capture the presentation before archiving a direct frame");
            finalBgra = Pixels;
        }
        bool prior = CaptureLayers;
        try
        {
            CaptureLayers = true;
            ReadPicking();
            return FrameArchive.Save(project, session, branch, tick, projection,
                new FrameImage(Width, Height, finalBgra, Ids, Depth, Normals, LightMap, ReversedZ, hud), observe, ui, context);
        }
        finally { CaptureLayers = prior; }
    }

    unsafe void Rasterize(int width, int height, int count, Matrix4x4 vp, bool picking, bool direct=false,bool replay=false)
    {
        int n = width * height;
        layersReadable = false;
        bool capture = CaptureLayers && !direct;
        if (capture && View != FrameView.Color)
            throw new InvalidOperationException("Layer capture requires the color view");
        if (capture && normals.Length != n)
        {
            normals = new NormalVisibility[n];
            lightMap = new DiffusePeak[n];
        }
        picking |= capture;
        Vector4 normalization = new(origin, scale);
        var sun = SunDirection;
        var parameters = GradeParameters;
        var lens = Lens;
        var transforms = Transforms.Span;
        if (transforms.Length>MaxTransforms) throw new ArgumentOutOfRangeException(nameof(Transforms));
        var prior=replay ? null : history;
        MotionDescriptor motion=default;
        if(prior!=null)
        {
            if(capture)throw new InvalidOperationException("Use separate frames for HDR layers and motion");
            if(!PreviousPositions.IsEmpty && PreviousPositions.Length!=count-staticCount)
                throw new ArgumentException("Expected one prior position per streamed vertex",nameof(PreviousPositions));
            bool valid=prior.Origin.W>0 && prior.Reversed==ReversedZ && ((Width==width && Height==height) || (direct && VariableRaster));
            prior.Prepare(transforms,TransformKeys.Span,valid);
            motion.Clip=valid?prior.Camera:Matrix4x4.Identity;
            motion.Origin=valid?prior.Origin:default;
            motion.Token=(ulong)Interlocked.Increment(ref nextMotionToken);
            motion.Debug=DebugMotion ? 1u :
                direct && UsesRayGuides ? 2u : 0u;
        }
        var points = Lights;
        if (!(LightSourceRadius >= 0 && LightSourceRadius <= 255f/64))
            throw new ArgumentOutOfRangeException(nameof(LightSourceRadius));
        uint radius = (uint)MathF.Round(LightSourceRadius*64);
        if (!(RayAmbient.Radius>=0 && RayAmbient.Radius<=1e12f && RayAmbient.Strength>=0 && RayAmbient.Strength<=1))
            throw new ArgumentOutOfRangeException(nameof(RayAmbient));
        if (!(RayIndirect.Radius>=0 && RayIndirect.Radius<=1e12f && RayIndirect.Strength>=0 && RayIndirect.Strength<=1))
            throw new ArgumentOutOfRangeException(nameof(RayIndirect));
        if (!Enum.IsDefined(RayShadows)) throw new ArgumentOutOfRangeException(nameof(RayShadows));
        if (View > FrameView.Lighting) throw new ArgumentOutOfRangeException(nameof(View));
        if (points.Length > MaxLights) throw new ArgumentOutOfRangeException(nameof(Lights));
        var shadowMask = RayPointShadowMask.Span;
        if (RayPointShadows && !shadowMask.IsEmpty && shadowMask.Length != points.Length)
            throw new ArgumentException("Expected one shadow flag per light", nameof(RayPointShadowMask));
        // Preserve the eight-float ABI and never mutate the host's array.
        Span<PointLight> submitted = RayPointShadows && !shadowMask.IsEmpty
            ? stackalloc PointLight[points.Length] : points;
        if (RayPointShadows)
            for (int i=0; i<points.Length; i++)
            {
                var point = points[i];
                if (!(point.Range > 0)) throw new ArgumentOutOfRangeException(nameof(Lights));
                if (!shadowMask.IsEmpty)
                    submitted[i] = shadowMask[i] ? point : point with { Range = -point.Range };
            }
        readable = false;
        if (!direct && bgra.Length != n * 4) bgra = new byte[n * 4];
        if (picking && ids.Length != n) { ids = new uint[n]; depth = new float[n]; }
        previousMotionToken=motion.Origin.W>0 ? motionToken : 0;
        motionToken=0;
        var emitters = ParticleEmitters.Span;
        var mirrors = Reflectors.Span;
        fixed (Reflector* materials=mirrors)
        fixed (Vertex* v = buffer) fixed (byte* px = bgra) fixed (uint* map = ids)
        fixed (float* z = depth) fixed (float* light = Lighting)
        fixed (byte* grade = gradeBytes) fixed (PointLight* lamps = submitted)
        fixed (byte* rgba=texture)
        fixed (DrawRange* runs=CollectionsMarshal.AsSpan(ranges))
        fixed (ParticleEmitter* sources=emitters)
        fixed (RigidTransform* transform=transforms)
        fixed (NormalVisibility* normal = normals) fixed (DiffusePeak* hdr = lightMap)
        fixed (Matrix4x4* models=prior?.Models)
        fixed (Vector4* positions=prior==null?default(ReadOnlySpan<Vector4>):PreviousPositions.Span)
        {
            motion.Models=models;
            motion.Positions=positions;
            if (forge_render_filtered_lighting((uint)width, (uint)height, v, (uint)count, (float*)&vp, direct ? null : px,
                    picking ? map : null, picking ? z : null, light,
                    (uint)View | (uint)RayShadows | (DirectionalShadows ? 0u : 32u) | (GpuCulling ? 64u : 0u) | (!SpatialSmoothing || direct && temporal ? 128u : 0u) |
                    (RayPointShadows ? 2048u : 0u) | (DeferredLighting ? 32768u : 0u) | (ReversedZ ? 16384u : 0u) |
                    (InverseSquareLights ? 8192u : 0u) | (direct ? 4096u : 0u) | (Bloom ? 512u : 0u) |
                    (UseShadowFlags ? 1024u : 0u) | ((uint)GradeMode << 16) | (radius << 24), grade,
                    (uint)gradeBytes.Length, (float*)&normalization, (float*)&sun, lamps, (uint)points.Length,
                    (uint)staticCount, revision, &parameters, texWidth, texHeight, rgba, textureRevision,
                    transform, (uint)transforms.Length, &lens,runs,(uint)ranges.Count,
                    capture ? normal : null, capture ? hdr : null,prior==null?null:&motion,sources,(uint)emitters.Length,materials,(uint)mirrors.Length,
                    RayAmbient.Radius,RayAmbient.SignedStrength,RayIndirect.Radius,RayIndirect.Strength,textureFilter) != 0)
                throw new InvalidOperationException(Marshal.PtrToStringUTF8(forge_renderer_error()));
        }
        prior?.Commit(vp,normalization,ReversedZ,transforms,!TransformKeys.IsEmpty);
        motionToken=motion.Token;
        onGpu = direct;
        PresentedWidth=PresentedHeight=0;
        readable = picking;
        layersReadable = capture;
    }

    public uint IdAt(int x, int y) =>
        readable && (uint)x < Width && (uint)y < Height ? ids[x + y * Width] : 0;

    public Vector2 Project(Vector3 point)
    {
        var p = TransformPoint(point, projection);
        return new((1 + p.X) * Width / 2, (1 - p.Y) * Height / 2);
    }

    static Vector3 TransformPoint(Vector3 point, Matrix4x4 matrix)
    {
        var h = Vector4.Transform(new Vector4(point, 1), matrix);
        return new Vector3(h.X, h.Y, h.Z) / h.W;
    }

    Vector3 Unproject(float x, float y, float z) =>
        TransformPoint(new Vector3(2 * x / Width - 1, 1 - 2 * y / Height, z), inverse);

    public Vector3? SurfaceAt(int x, int y) =>
        IdAt(x, y) == 0 ? null : Unproject(x + .5f, y + .5f, depth[x + y * Width]);

    public Vector3? GroundAt(float x, float y, float elevation = 0)
    {
        if (Width == 0) return null;
        var near = Unproject(x, y, 0);
        var ray = Unproject(x, y, 1) - near;
        return Math.Abs(ray.Y) < 1e-6f ? null : near + ray * ((elevation - near.Y) / ray.Y);
    }
}
