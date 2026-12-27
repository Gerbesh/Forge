namespace Forge;

public sealed partial class ReconstructionController
{
    Task<DisplayPair>? generation;
    DisplayPair.Size generationSize;
    string? generationPath;

    internal GenerationPaths Generation=>(session as FsrSession)?.Generation ?? GenerationPaths.None;
    public bool GenerationPreparing { get; private set; }
    public string GenerationReason { get; private set; }="";

    /// <summary>Poll once per frame after selection and any input resize, before Submit.
    /// Pass the trusted modules to combine FSR generation with standalone DX12 DLSS,
    /// DLAA or XeSS. Pass null to detach and retire that generator. FSR upscaling
    /// provides its own generator. Extra swaps also require PresentIntermediates.</summary>
    public void UpdateFrameGeneration(ReconstructionModules? modules)
    {
        CheckOwner();
        if (!configured) throw new InvalidOperationException("Select a method before frame generation");
        var settings=Requested;
        bool active=Active==settings.Method;
        renderer.Generator=null;
        GenerationReason="";
        GenerationPreparing=false;
        var size=new DisplayPair.Size(OutputWidth,OutputHeight,renderer.ReversedZ);
        string? library=modules?.Library(ReconstructionMethod.Fsr);
        bool desired=modules!=null &&
            settings.Method is ReconstructionMethod.Dlss or ReconstructionMethod.Xess;
        if (desired && renderer.VulkanEffect.Record!=0)
        {
            GenerationReason="FSR generation requires Direct3D 12";
            desired=false;
        }
        if (desired && library==null)
        {
            GenerationReason="No FSR generation module configured";
            desired=false;
        }
        if (generation!=null && (!desired || size!=generationSize || generationPath!=library))
        {
            // Poll after detaching. Never unload descriptors still in flight.
            if (!generation.IsCompleted || generation.Result.Used && !FrameRenderer.TryDrainDx12())
            {
                GenerationPreparing=desired;
                return;
            }
            generation.Result.Dispose();
            generation=null;
        }
        if (!desired) return;
        generation??=DisplayPair.Start(generationPath=library!,generationSize=size);
        GenerationPreparing=!generation.IsCompleted;
        if (GenerationPreparing) return;
        var pair=generation.Result;
        if (settings.RayReconstruction && !pair.SupportsGuides && pair.Reason.Length==0)
        {
            GenerationReason="Ray reconstruction pairs require renderer and FSR module ABI v7";
            return;
        }
        if (active && settings.RayReconstruction && renderer.Dx12Effect.DynamicInput &&
            !pair.SupportsDynamicGuides && pair.Reason.Length==0)
        {
            GenerationReason="Variable ray reconstruction pairs require FSR module ABI v10";
            return;
        }
        if (active && pair.Bind(renderer.Dx12Effect)) renderer.Generator=pair;
        GenerationReason=pair.Reason;
    }

    /// <summary>Call once after Submit and before PresentScaled or PresentCanvas in place of SetFrame.
    /// Pass the actual window, sync mode and a right-handed view without projection.
    /// Mark layered views (quads or filter) and opt into RepeatPairOverlays to pair them.
    /// Animated permits motion unknown to the renderer, e.g. shader animation.
    /// True means a pose was requested. Check LastIntermediatePresented after Present
    /// for the actual result. Unsupported or idle frames use ordinary reconstruction.</summary>
    public bool TrySetWindowFrame(FsrCamera camera,System.Numerics.Matrix4x4 view,float elapsedMilliseconds,
        nint window,bool sync,bool layered=false,bool animated=false,float sharpness=0)
    {
        CheckOwner();
        if ((Active==ReconstructionMethod.Fsr || renderer.Chained) &&
            renderer.CanPresentPair(window,sync,!layered) && renderer.InterpolationMotion(animated))
        {
            if (renderer.Chained) renderer.Generator!.Arm(camera,view,elapsedMilliseconds);
            else SetWindowFrame(camera,view,elapsedMilliseconds,sharpness);
            return true;
        }
        SetFrame(camera,elapsedMilliseconds,sharpness);
        return false;
    }

    void CloseGeneration()
    {
        if (generation!=null)
        {
            var pair=generation.GetAwaiter().GetResult();
            if (pair.Used) FrameRenderer.DrainDx12();
            pair.Dispose();
        }
    }
}
