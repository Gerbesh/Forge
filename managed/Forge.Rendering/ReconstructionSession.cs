using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;

namespace Forge;

/// <summary>One optional reconstruction owner for a prepared Direct3D 12 or Vulkan renderer.
/// Enable during loading. Dispose on the render thread before replacing the effect
/// or shutting down the renderer. Use TryConfigure after resizing or changing depth.</summary>
public abstract unsafe partial class ReconstructionSession : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct State
    {
        public uint Stage, Result;
        public int Width, Height;
        public uint Evaluations, Resets;

        public readonly string Describe()
        {
            string stage = Stage switch {
                1 => "runtime initialization", 2 => "capability query", 3 => "feature availability",
                4 => "resolution query", 5 => "GPU resources", 6 => "feature creation",
                7 => "incompatible frame or depth convention", 8 => "evaluation",
                9 => "another NGX session owns this device", 10 => "module initialization failed",
                11 => "missing frame parameters", 12 => "frame generation context",
                13 => "frame generation configuration", 14 => "frame generation inputs",
                15 => "frame interpolation", 16 => "Vulkan setup", 17 => "Vulkan extensions",
                _ => "invalid module configuration"
            };
            return $"{stage} (0x{Result:X8})";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Config
    {
        public int Size, Mode, Width, Height, Reversed;
        public byte* Project;
        public char* Directory;
        public char* Cache;
        public nint Session;
        public State State;
    }

    [DllImport("forge_renderer")]
    static extern int forge_renderer_visit_dx12(nint visitor, Config* context);

    [DllImport("forge_renderer")]
    static extern int forge_renderer_visit_vulkan(nint visitor, Config* context);

    [DllImport("forge_renderer")]
    static extern int forge_renderer_visit_vulkan_shared(nint visitor, Config* context);

    // VkDevice has no AddRef. Prevent shutdown from invalidating plug-in objects
    // between setup and the final NGX shutdown, including a failed constructor.
    static readonly object deviceLock = new();
    static int vulkanOwners;
    internal static void ShutdownDevice(Action shutdown)
    {
        lock (deviceLock)
        {
            if (vulkanOwners!=0) throw new InvalidOperationException("Dispose Vulkan reconstruction before shutdown");
            ReflexSession.ShutdownDevice(shutdown);
        }
    }

    readonly FrameRenderer renderer;
    readonly bool vulkan;
    VulkanEffect vkEffect;
    bool Installed => vulkan ? renderer.VulkanEffect==vkEffect : renderer.Dx12Effect==effect;
    Dx12Effect effect;
    readonly bool previousTemporal;
    readonly delegate* unmanaged[Cdecl]<nint, State*, void> read;
    readonly delegate* unmanaged[Cdecl]<nint, void> close;
    readonly nint configure;
    bool reversed;
    nint module;

    private protected nint Context
    {
        get
        {
            ObjectDisposedException.ThrowIf(module == 0, this);
            return effect.Context;
        }
    }

    private protected int ModeId { get; private set; }
    public int OptimalWidth { get; private set; }
    public int OptimalHeight { get; private set; }
    public int RenderWidth { get; private set; }
    public int RenderHeight { get; private set; }
    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }
    public int JitterPhases { get; private set; }

    /// <summary>Actual evaluations, not presentations of an unchanged texture.</summary>
    public (uint Evaluations, uint Resets, string Stage) Statistics
    {
        get
        {
            ObjectDisposedException.ThrowIf(module == 0, this);
            State state = default;
            read(effect.Context, &state);
            return (state.Evaluations, state.Resets, state.Describe());
        }
    }

    internal readonly record struct Binding(nint Library, Config Config, nint Record, nint Read, nint Close, nint Configure)
    {
        public bool Vulkan { get; init; }
        public void CloseUnused()
        {
            if (Library == 0) return;
            ((delegate* unmanaged[Cdecl]<nint,void>)Close)(Config.Session);
            NativeLibrary.Free(Library);
            if (Vulkan) lock (deviceLock) vulkanOwners--;
        }
    }

    private protected ReconstructionSession(FrameRenderer renderer, Binding binding,string rangeSymbol,
        bool rayGuides=false)
    {
        var (module, config, record, read, close, configure) = binding;
        this.renderer = renderer;
        this.module = module;
        vulkan = binding.Vulkan;
        // Vulkan DLSS shares the same range query for SR and ray guides.
        if (vulkan) rangeSymbol = rangeSymbol=="forge_xess_range" ? "forge_vk_xess_range" : "forge_vk_dlss_range";
        NativeLibrary.TryGetExport(module,rangeSymbol,out queryRange);
        this.read = (delegate* unmanaged[Cdecl]<nint, State*, void>)read;
        this.close = (delegate* unmanaged[Cdecl]<nint, void>)close;
        effect = new Dx12Effect(record, config.Session) {
            Reconstruct = true, RayGuides=rayGuides
        };
        this.configure = configure;
        previousTemporal = renderer.TemporalReconstruction;
        Apply(config);
        renderer.TemporalReconstruction = true;
        if (vulkan)
            renderer.VulkanEffect = vkEffect = new VulkanEffect(record,config.Session)
                { Reconstruct=true, ReactiveMask=true, RayGuides=rayGuides };
        else renderer.Dx12Effect = effect;
    }

    void Apply(Config config)
    {
        reversed = config.Reversed != 0;
        ModeId = config.Mode;
        OutputWidth = config.Width;
        OutputHeight = config.Height;
        OptimalWidth = config.State.Width;
        OptimalHeight = config.State.Height;
        if (vkEffect.DynamicInput) renderer.VulkanEffect = vkEffect = vkEffect with { DynamicInput=false };
        if (effect.DynamicInput) renderer.Dx12Effect = effect = effect with { DynamicInput=false };
        UseSize(OptimalWidth,OptimalHeight,false);
    }

    // Optional capabilities may change when the native feature is recreated.
    private protected void SetPairSupport(bool pairs,bool dynamicPairs)
    {
        renderer.Dx12Effect = effect = effect with { SupportsPairs=pairs, SupportsDynamicPairs=dynamicPairs };
    }

    private protected void UseSize(int width,int height,bool dynamicInput)
    {
        if (dynamicInput)
        {
            if (!Installed || renderer.ReversedZ!=reversed)
                throw new InvalidOperationException("Reconfigure the native recorder first");
            if (vulkan) renderer.VulkanEffect = vkEffect = vkEffect with { DynamicInput=true };
            else renderer.Dx12Effect = effect = effect with { DynamicInput=true };
        }
        RenderWidth = width;
        RenderHeight = height;
        // Eight samples per output pixel. Round up to an even cycle.
        int phases = Math.Min(128,2 * (int)Math.Ceiling(4.0 * OutputWidth * OutputHeight / (width * height)));
        if (!dynamicInput || JitterPhases!=phases) renderer.SetReconstructionJitter(phases,dynamicInput);
        JitterPhases = phases;
    }

    static void Validate<TMode>(int width,int height,TMode mode) where TMode : struct, Enum
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || width*height > 16_777_216)
            throw new ArgumentOutOfRangeException(nameof(width));
    }

    /// <summary>Call between frames after changing output size, quality or ReversedZ.
    /// No-op for the current configuration. Failure retains the previous feature.</summary>
    private protected bool Configure<TMode>(int width,int height,TMode mode,out string reason) where TMode : struct, Enum
    {
        ObjectDisposedException.ThrowIf(module == 0, this);
        Validate(width,height,mode);
        if (!Installed) throw new InvalidOperationException("Reconstruction effect was replaced");
        reason = "";
        if (width == OutputWidth && height == OutputHeight && Convert.ToInt32(mode) == ModeId && renderer.ReversedZ == reversed)
            return true;
        if (!renderer.ProbeDevice.HasValue)
        {
            if (vulkan) FrameRenderer.DrainVulkan();
            else FrameRenderer.DrainDx12();
        }
        Config cfg = new() { Size = sizeof(Config), Mode = Convert.ToInt32(mode), Width = width, Height = height,
            Reversed = renderer.ReversedZ ? 1 : 0, Session = effect.Context };
        bool success = vulkan
            ? forge_renderer_visit_vulkan(configure,&cfg)==0 && cfg.Session!=0
            : ((delegate* unmanaged[Cdecl]<Config*, int>)configure)(&cfg)!=0;
        if (!success) { reason = cfg.State.Describe(); return false; }
        Apply(cfg);
        return true;
    }

    private protected static bool Start<TMode,T>(FrameRenderer renderer, string library, Guid? project,
        ReconstructionMethod method, int width, int height, TMode mode, Func<FrameRenderer,Binding,T> create,
        [NotNullWhen(true)] out T? session, out string reason, bool rayGuides=false)
        where TMode : struct, Enum where T : ReconstructionSession
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (!Path.IsPathFullyQualified(library)) throw new ArgumentException("Expected absolute module path", nameof(library));
        if (project == Guid.Empty) throw new ArgumentException("Expected project GUID", nameof(project));
        Validate(width,height,mode);
        session = null;
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        { reason = "Requires Windows x64"; return false; }
        if (renderer.Dx12Effect.Record != 0 || renderer.VulkanEffect.Record != 0)
        { reason = "A native effect is already installed"; return false; }
        if (renderer.ProbeDevice==0 && !FrameRenderer.VulkanSetupAvailable)
        { reason = "Requires a prepared Windows x64 DX12 or Vulkan device"; return false; }
        if (!Load(library,project,method,width,height,Convert.ToInt32(mode),renderer.ReversedZ,
            renderer.ProbeDevice.GetValueOrDefault(),
            out var binding,out reason,rayGuides)) return false;
        try { session = create(renderer,binding); }
        catch { binding.CloseUnused(); throw; }
        return true;
    }

    // The background loader holds its own device reference. No callbacks into the
    // renderer or changes to its state are allowed on that path.
    static bool Load(string library, Guid? project, ReconstructionMethod method, int width, int height,
        int mode, bool reversed, nint device, out Binding binding, out string reason,bool rayGuides=false)
    {
        binding = default;
        var (prefix,runtime)=method switch {
            ReconstructionMethod.Dlss=>("forge_dlss_",DlssRuntime(rayGuides)),
            ReconstructionMethod.Fsr=>("forge_fsr_","amd_fidelityfx_upscaler_dx12.dll"),
            ReconstructionMethod.Xess=>("forge_xess_","libxess.dll"),
            _=>throw new ArgumentOutOfRangeException(nameof(method))
        };
        string directory = Path.GetDirectoryName(library)!;
        if (!File.Exists(library) || !File.Exists(Path.Combine(directory, runtime)))
        { reason = "Reconstruction module or runtime missing"; return false; }
        nint module = 0, close = 0;
        bool vk = false;
        Config cfg = default;
        try
        {
            string? cache = project.HasValue ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Forge", "NGX", project.Value.ToString("N")) : null;
            if (cache != null) Directory.CreateDirectory(cache);
            module = NativeLibrary.Load(library);
            string vkPrefix = prefix.Replace("forge_", "forge_vk_");
            bool shared = method==ReconstructionMethod.Xess &&
                NativeLibrary.TryGetExport(module,vkPrefix+"prepare_shared",out _);
            vk = shared || method==ReconstructionMethod.Dlss &&
                NativeLibrary.TryGetExport(module,vkPrefix+"prepare",out _);
            if (vk)
            {
                if (device!=0)
                { reason = "Vulkan reconstruction requires a Vulkan device"; return false; }
                if (rayGuides && !FrameRenderer.VulkanGuidesAvailable)
                { reason = "Vulkan ray guides require renderer ABI v12"; return false; }
                prefix=vkPrefix;
            }
            if (method==ReconstructionMethod.Fsr)
            {
                NativeLibrary.GetExport(module,"forge_fsr_frame");
                NativeLibrary.GetExport(module,"forge_fsr_provider");
            }
            nint visitor = NativeLibrary.GetExport(module, prefix+(shared ? "prepare_shared" : rayGuides ? "prepare_ray" : "prepare"));
            nint record = NativeLibrary.GetExport(module, prefix+"record");
            nint read = NativeLibrary.GetExport(module, prefix+"state");
            nint configure = NativeLibrary.GetExport(module, prefix+"configure");
            close = NativeLibrary.GetExport(module, prefix+"close");
            fixed (byte* id = project.HasValue ? Encoding.ASCII.GetBytes(project.Value.ToString("D") + "\0") : null)
            fixed (char* folder = directory, data = cache)
            {
                cfg = new Config { Size = sizeof(Config), Mode = mode, Width = width, Height = height,
                    Reversed = reversed ? 1 : 0, Project = id, Directory = folder, Cache = data };
                if (vk)
                {
                    lock (deviceLock)
                    {
                        // NGX shutdown is device-wide, even when two modules
                        // were loaded from different copies of the same DLL.
                        if (vulkanOwners!=0)
                        { reason="Another Vulkan reconstruction session owns this device"; return false; }
                        int rc = shared ? forge_renderer_visit_vulkan_shared(visitor,&cfg)
                            : forge_renderer_visit_vulkan(visitor,&cfg);
                        if (rc!=0)
                        { reason="Prepare Forge with WGPU_BACKEND=vulkan before enabling Vulkan reconstruction"; return false; }
                        if (cfg.Session!=0) vulkanOwners++;
                    }
                }
                else if (device != 0) ((delegate* unmanaged[Cdecl]<Config*,nint,void>)visitor)(&cfg,device);
                else if (forge_renderer_visit_dx12(visitor, &cfg) != 0)
                { reason = "Prepare Forge with WGPU_BACKEND=dx12 before enabling reconstruction"; return false; }
            }
            if (cfg.Session == 0) { reason = cfg.State.Describe(); return false; }
            cfg.Project = null;
            cfg.Directory = cfg.Cache = null;
            binding = new Binding(module, cfg, record, read, close, configure) { Vulkan=vk };
            module = 0;
            reason = "";
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or IOException or UnauthorizedAccessException)
        { reason = ex.Message; return false; }
        finally
        {
            if (module != 0)
            {
                if (cfg.Session != 0)
                {
                    ((delegate* unmanaged[Cdecl]<nint,void>)close)(cfg.Session);
                    if (vk) lock (deviceLock) vulkanOwners--;
                }
                NativeLibrary.Free(module);
            }
        }
    }

    public void Dispose()
    {
        if (module == 0) return;
        if (Installed)
        {
            if (vulkan) renderer.VulkanEffect = default;
            else renderer.Dx12Effect = default;
            renderer.TemporalReconstruction = previousTemporal;
            renderer.SetReconstructionJitter(0);
        }
        if (!renderer.ProbeDevice.HasValue)
        {
            if (vulkan) FrameRenderer.DrainVulkan();
            else FrameRenderer.DrainDx12();
        }
        close(effect.Context);
        NativeLibrary.Free(module);
        if (vulkan) lock (deviceLock) vulkanOwners--;
        module = 0;
    }
}
