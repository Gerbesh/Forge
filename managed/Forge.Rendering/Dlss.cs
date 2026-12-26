using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;

namespace Forge;

public enum DlssMode { Dlaa, Quality, Balanced, Performance, UltraPerformance }

/// <summary>One optional NGX owner for a prepared Direct3D 12 renderer.
/// Enable during loading. Dispose on the render thread before replacing the effect
/// or shutting down the renderer. Use TryConfigure after resizing or changing depth.</summary>
public sealed unsafe class DlssSession : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct State
    {
        public uint Stage, Result;
        public int Width, Height;
        public uint Evaluations, Resets;

        public readonly string Describe()
        {
            string stage = Stage switch {
                1 => "NGX initialization", 2 => "capability query", 3 => "DLSS availability",
                4 => "resolution query", 5 => "D3D12 startup commands", 6 => "feature creation",
                7 => "incompatible frame or depth convention", 8 => "evaluation",
                9 => "another NGX session owns this device", 10 => "module initialization failed",
                _ => "invalid module configuration"
            };
            return $"{stage} (0x{Result:X8})";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Config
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

    readonly FrameRenderer renderer;
    readonly Dx12Effect effect;
    readonly bool previousTemporal;
    readonly delegate* unmanaged[Cdecl]<nint, State*, void> read;
    readonly delegate* unmanaged[Cdecl]<nint, void> close;
    readonly delegate* unmanaged[Cdecl]<Config*, int> configure;
    bool reversed;
    nint module;

    public DlssMode Mode { get; private set; }
    public int RenderWidth { get; private set; }
    public int RenderHeight { get; private set; }
    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }
    public int JitterPhases { get; private set; }

    /// <summary>Actual NGX evaluations, not presentations of an unchanged texture.</summary>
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

    DlssSession(FrameRenderer renderer, nint module, Config config, nint record, nint read, nint close, nint configure)
    {
        this.renderer = renderer;
        this.module = module;
        this.read = (delegate* unmanaged[Cdecl]<nint, State*, void>)read;
        this.close = (delegate* unmanaged[Cdecl]<nint, void>)close;
        effect = new Dx12Effect(record, config.Session) { Reconstruct = true };
        this.configure = (delegate* unmanaged[Cdecl]<Config*, int>)configure;
        previousTemporal = renderer.TemporalReconstruction;
        Apply(config);
        renderer.TemporalReconstruction = true;
        renderer.Dx12Effect = effect;
    }

    void Apply(Config config)
    {
        reversed = config.Reversed != 0;
        Mode = (DlssMode)config.Mode;
        OutputWidth = config.Width;
        OutputHeight = config.Height;
        RenderWidth = config.State.Width;
        RenderHeight = config.State.Height;
        // Eight samples per output pixel. Round up to an even cycle.
        JitterPhases = 2 * (int)Math.Ceiling(4.0 * OutputWidth * OutputHeight / (RenderWidth * RenderHeight));
        renderer.SetReconstructionJitter(JitterPhases);
    }

    static void Validate(int width,int height,DlssMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || width*height > 16_777_216)
            throw new ArgumentOutOfRangeException(nameof(width));
    }

    /// <summary>Call between frames after changing output size, quality or ReversedZ.
    /// No-op for the current configuration. Failure retains the previous feature.</summary>
    public bool TryConfigure(int width,int height,DlssMode mode,out string reason)
    {
        ObjectDisposedException.ThrowIf(module == 0, this);
        Validate(width,height,mode);
        if (renderer.Dx12Effect != effect) throw new InvalidOperationException("DLSS effect was replaced");
        reason = "";
        if (width == OutputWidth && height == OutputHeight && mode == Mode && renderer.ReversedZ == reversed)
            return true;
        FrameRenderer.DrainDx12();
        Config cfg = new() { Size = sizeof(Config), Mode = (int)mode, Width = width, Height = height,
            Reversed = renderer.ReversedZ ? 1 : 0, Session = effect.Context };
        if (configure(&cfg) == 0) { reason = cfg.State.Describe(); return false; }
        Apply(cfg);
        return true;
    }

    /// <summary>Use an absolute, trusted ForgeDlss.dll path, beside the signed
    /// release nvngx_dlss.dll. Supply the game's stable, nonempty project GUID.
    /// On failure no native effect is installed. The host chooses its fallback.</summary>
    public static bool TryEnable(FrameRenderer renderer, string library, Guid project, int width, int height,
        DlssMode mode, [NotNullWhen(true)] out DlssSession? session, out string reason)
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
        string directory = Path.GetDirectoryName(library)!;
        if (!File.Exists(library) || !File.Exists(Path.Combine(directory, "nvngx_dlss.dll")))
        { reason = "DLSS module or runtime missing"; return false; }
        nint module = 0, close = 0;
        Config cfg = default;
        try
        {
            string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Forge", "NGX", project.ToString("N"));
            Directory.CreateDirectory(cache);
            module = NativeLibrary.Load(library);
            nint visitor = NativeLibrary.GetExport(module, "forge_dlss_prepare");
            nint record = NativeLibrary.GetExport(module, "forge_dlss_record");
            nint read = NativeLibrary.GetExport(module, "forge_dlss_state");
            nint configure = NativeLibrary.GetExport(module, "forge_dlss_configure");
            close = NativeLibrary.GetExport(module, "forge_dlss_close");
            fixed (byte* id = Encoding.ASCII.GetBytes(project.ToString("D") + "\0"))
            fixed (char* folder = directory, data = cache)
            {
                cfg = new Config { Size = sizeof(Config), Mode = (int)mode, Width = width, Height = height,
                    Reversed = renderer.ReversedZ ? 1 : 0, Project = id, Directory = folder, Cache = data };
                if (forge_renderer_visit_dx12(visitor, &cfg) != 0)
                { reason = "Prepare Forge with WGPU_BACKEND=dx12 before enabling DLSS"; return false; }
            }
            if (cfg.Session == 0) { reason = cfg.State.Describe(); return false; }
            session = new DlssSession(renderer, module, cfg, record, read, close, configure);
            reason = "";
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or IOException or UnauthorizedAccessException)
        { reason = ex.Message; return false; }
        finally
        {
            if (session == null && module != 0)
            {
                if (cfg.Session != 0) ((delegate* unmanaged[Cdecl]<nint,void>)close)(cfg.Session);
                NativeLibrary.Free(module);
            }
        }
    }

    public void Dispose()
    {
        if (module == 0) return;
        if (renderer.Dx12Effect == effect)
        {
            renderer.Dx12Effect = default;
            renderer.TemporalReconstruction = previousTemporal;
            renderer.SetReconstructionJitter(0);
        }
        FrameRenderer.DrainDx12();
        close(effect.Context);
        NativeLibrary.Free(module);
        module = 0;
    }
}
