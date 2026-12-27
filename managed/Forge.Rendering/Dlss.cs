using System.Diagnostics.CodeAnalysis;

namespace Forge;

public enum DlssMode { Dlaa, Quality, Balanced, Performance, UltraPerformance }

/// <summary>Optional NVIDIA DLSS Super Resolution integration. Dispose before shutdown.</summary>
public sealed class DlssSession : ReconstructionSession
{
    internal DlssSession(FrameRenderer renderer, Binding binding) : base(renderer,binding) { }

    public DlssMode Mode => (DlssMode)ModeId;

    /// <summary>Change quality, output size or depth convention between frames.</summary>
    public bool TryConfigure(int width, int height, DlssMode mode, out string reason)
        => Configure(width,height,mode,out reason);

    /// <summary>Use the absolute path of a trusted ForgeDlss.dll module beside the signed
    /// nvngx_dlss.dll runtime. Supply the game’s stable, nonempty project GUID.
    /// On failure no native effect is installed. The host chooses its fallback.</summary>
    public static bool TryEnable(FrameRenderer renderer, string library, Guid project, int width, int height,
        DlssMode mode, [NotNullWhen(true)] out DlssSession? session, out string reason)
        => Start(renderer,library,project,"forge_dlss_","nvngx_dlss.dll",width,height,mode,
            static (r,b) => new DlssSession(r,b),out session,out reason);
}
