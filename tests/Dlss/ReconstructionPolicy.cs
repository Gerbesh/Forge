using Forge;

internal static class ReconstructionPolicy
{
    // This check needs neither an adapter nor a vendor SDK.
    internal static void Check()
    {
        static void Invalid(Action action)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            throw new Exception("Invalid reconstruction settings accepted");
        }

        var view = new FrameRenderer { TemporalReconstruction = true, TemporalCycles = 2 };
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "absent.dll");
        var project = Guid.NewGuid();
        foreach (var mode in Enum.GetValues<XessMode>())
            if (XessSession.TryEnable(view,path,1920,1080,mode,out var xe,out var reason) ||
                xe != null || string.IsNullOrEmpty(reason))
                throw new Exception($"Missing XeSS module accepted for {mode}");
        foreach (var mode in Enum.GetValues<DlssMode>())
            if (DlssSession.TryEnable(view,path,project,2560,1440,mode,out var nv,out var reason) ||
                nv != null || string.IsNullOrEmpty(reason))
                throw new Exception($"Missing DLSS module accepted for {mode}");
        Invalid(()=>DlssSession.TryEnable(view,path,Guid.Empty,1920,1080,DlssMode.Dlaa,out _,out _));
        Invalid(()=>XessSession.TryEnable(view,"relative.dll",1920,1080,XessMode.NativeAA,out _,out _));
        Invalid(()=>XessSession.TryEnable(view,path,0,1080,XessMode.NativeAA,out _,out _));
        Invalid(()=>DlssSession.TryEnable(view,path,project,8192,8192,DlssMode.Quality,out _,out _));
        Invalid(()=>XessSession.TryEnable(view,path,1920,1080,(XessMode)17,out _,out _));
        if (view.Dx12Effect.Record!=0 || !view.TemporalReconstruction || view.TemporalCycles!=2)
            throw new Exception("Fallback changed renderer state");
        Console.WriteLine("Reconstruction configuration and missing-module fallback passed");
    }
}
