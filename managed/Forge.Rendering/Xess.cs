using System.Diagnostics.CodeAnalysis;

namespace Forge;

public enum XessMode { NativeAA, Quality, Balanced, Performance, UltraPerformance, UltraQuality, UltraQualityPlus }

/// <summary>Optional Intel XeSS-SR integration. Dispose before shutdown.</summary>
public sealed class XessSession : ReconstructionSession
{
    internal XessSession(FrameRenderer renderer, Binding binding) : base(renderer,binding,"forge_xess_range") { }

    public XessMode Mode => (XessMode)ModeId;

    /// <summary>Change quality, output size or depth convention between frames.</summary>
    public bool TryConfigure(int width, int height, XessMode mode, out string reason)
        => Configure(width,height,mode,out reason);

    /// <summary>Use the absolute path of a trusted ForgeXess.dll or ForgeXessVulkan.dll beside the signed
    /// libxess.dll runtime.
    /// On failure no native effect is installed. The host chooses its fallback.</summary>
    public static bool TryEnable(FrameRenderer renderer, string library, int width, int height,
        XessMode mode, [NotNullWhen(true)] out XessSession? session, out string reason)
        => Start(renderer,library,null,ReconstructionMethod.Xess,width,height,mode,
            static (r,b) => new XessSession(r,b),out session,out reason);
}
