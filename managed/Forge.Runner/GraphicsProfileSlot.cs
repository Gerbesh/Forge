namespace Forge;

// Keep disk I/O off the render thread. A preview or automatic fallback never
// replaces a player's last explicit choice. Serialize even rapid Apply clicks.
internal sealed class GraphicsProfileSlot
{
    readonly string directory;
    readonly Task<(GraphicsProfileStatus Status,GraphicsProfile Value)> reading;
    Task<bool>? writing;
    GraphicsProfile? saved, pending, submitted;
    GraphicsProfileStatus? loaded;
    int writes;
    bool skipped, restored, adjusted, failed, refresh;
    string? adjustment;

    internal GraphicsProfileSlot(string directory)
    {
        this.directory=Path.GetFullPath(directory);
        reading=Task.Run(()=>
        {
            var status=GraphicsProfile.Read(this.directory,out var value);
            return (status,value);
        });
    }

    internal bool Ready=>reading.IsCompleted;
    internal void Preview()
    {
        // A shortcut during device discovery takes priority over delayed restore.
        if (loaded==null) skipped=true;
        pending=null;
    }

    internal GraphicsProfile? Restore(ReconstructionCatalog catalog,bool rays,bool reflectors,Func<ReconstructionSettings,bool> canGenerate,bool supportsReflex)
    {
        var result=reading.GetAwaiter().GetResult();
        loaded=result.Status;
        if (loaded!=GraphicsProfileStatus.Loaded) return null;
        saved=result.Value;
        if (skipped) return null;
        var current=result.Value.Resolve(catalog,rays,reflectors);
        // Resolve knows about FSR. The active presenter can instead generate
        // through a separate Streamline profile without an AMD module.
        current=current with { FrameGeneration=result.Value.FrameGeneration && canGenerate(current.Mode) };
        if (current.Reflex!=ReflexMode.Off && !supportsReflex)
            current=current with { Reflex=ReflexMode.Off };
        restored=true;
        var original=result.Value;
        adjusted=current!=original;
        adjustment=current.Mode.Method!=original.Mode.Method ? "Method" :
            current.Mode.Preset!=original.Mode.Preset ? "Preset" :
            !rays && current.Light!=original.Light ? "Rays" :
            current.Light.Reflections!=original.Light.Reflections ? "Reflections" :
            current.Mode.RayReconstruction!=original.Mode.RayReconstruction ? "RayReconstruction" :
            current.FrameGeneration!=original.FrameGeneration ? "FrameGeneration" :
            current.Reflex!=original.Reflex ? "Reflex" : null;
        return current;
    }

    internal bool NeedsConfirmation=>pending!=null;
    internal bool Changed(GraphicsProfile choice)=>failed || choice!=(pending ?? submitted ?? saved);
    internal void Request(GraphicsProfile choice)
    {
        pending=choice;
        failed=false;
    }

    internal void Confirm(GraphicsProfile current,bool ok)
    {
        if (pending is not { } expected) return;
        pending=null;
        if (expected!=current || !ok)
        {
            failed=refresh=true;
            return;
        }
        var previous=writing;
        submitted=expected;
        writing=Task.Run(async ()=>
        {
            if (previous!=null) await previous.ConfigureAwait(false);
            return expected.TrySave(directory);
        });
        writes++;
    }

    internal bool Poll(bool wait=false)
    {
        bool redraw=refresh;
        refresh=false;
        if (writing==null || !wait && !writing.IsCompleted) return redraw;
        if (writing.GetAwaiter().GetResult())
        {
            saved=submitted;
            adjusted=false;
            adjustment=null;
        }
        else failed=true;
        writing=null;
        submitted=null;
        return true;
    }

    internal string? Notice(bool ru)
    {
        if (failed) return ru ? "Настройки не сохранены" : "Settings could not be saved";
        if (pending!=null || submitted!=null) return ru ? "Сохранение…" : "Saving…";
        if (adjusted)
        {
            string method=saved?.Mode.Method switch {
                ReconstructionMethod.Fsr=>"FSR", ReconstructionMethod.Xess=>"XeSS", _=>"DLSS"
            };
            return adjustment switch {
                "Method"=>method+(ru ? " недоступен, включён TAA" : " unavailable, using TAA"),
                "Preset"=>ru ? "Выбран другой уровень качества" : "Using a different preset",
                "Reflex"=>ru ? "NVIDIA Reflex недоступен" : "NVIDIA Reflex unavailable",
                "FrameGeneration"=>ru ? "Генерация кадров недоступна" : "Frame generation unavailable",
                "Rays"=>ru ? "Трассировка недоступна" : "Ray tracing unavailable",
                "Reflections"=>ru ? "В сцене нет отражений" : "No reflectors in this scene",
                _=>ru ? "Ray Reconstruction недоступен" : "Ray Reconstruction unavailable"
            };
        }
        if (saved==null && loaded is GraphicsProfileStatus.Invalid or GraphicsProfileStatus.Unavailable)
            return ru ? "Не удалось прочитать настройки" : "Could not read settings";
        return null;
    }

    internal object Report()
    {
        Poll(wait:true);
        return new { load=loaded?.ToString(),restored,adjusted,adjustment,skipped,writes,failed,
            pending=pending!=null,method=saved?.Mode.Method.ToString(),preset=saved?.Mode.Preset.ToString(),
            guided=saved?.Mode.RayReconstruction,frameGeneration=saved?.FrameGeneration,reflex=saved?.Reflex.ToString() };
    }

    internal void Close()
    {
        reading.GetAwaiter().GetResult();
        Poll(wait:true);
    }
}
