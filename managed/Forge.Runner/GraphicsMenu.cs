using Forge.UI;
using static Forge.WindowWidgets;

namespace Forge;

internal static class WindowWidgets
{
    internal static UiNode Label(string id, string text, int length, int size, bool bold = false, string color = "#EAF3F6")
        => new(id, "text") { Length = length, Text = text, Size = size, Bold = bold, Color = color };

    internal static UiNode Button(string id, string caption, int length) =>
        new(id, "button") { Length = length, Action = id, Text = caption, Size = 16, PadX = 8, Align = "center",
                            Bold = true, Fill = "#1D3442", Color = "#EAF3F6", Radius = 7 };
}

// Alternative to the single-provider command line. The first scene always
// uses TAA or Off while the standalone recorders are probed on the device.
internal sealed class GraphicsMenu : IDisposable
{
    static readonly ReconstructionMethod[] methods=[ReconstructionMethod.Taa,ReconstructionMethod.Dlss,
        ReconstructionMethod.Fsr,ReconstructionMethod.Xess,ReconstructionMethod.Off];
    internal readonly ReconstructionModules Modules;
    readonly StreamlineOutput? stream;
    UiRect viewport;
    readonly CancellationTokenSource stop=new();
    Task<ReconstructionCatalog>? pending;
    ReconstructionCatalog? catalog;
    readonly bool hasReflectors, fixedResolution, inspectGuides;
    bool ru;
    internal void Language(string language)
    {
        ru=language=="ru";
        Layout=null;
    }
    readonly bool rays=FrameRenderer.SupportsRayShadows;
    bool lightingTab, latencyTab, editing;
    internal bool SupportsReflex { get; init; }
    internal ReflexMode Reflex { get; private set; }
    ReflexMode reflexChoice;
    bool confirmed,failed;
    ReflexStatistics gameLatency;
    internal void UpdateGameLatency(ReflexStatistics stats)
    {
        if (stats.Measured==gameLatency.Measured) return;
        gameLatency=stats;
        dirty=true;
    }

    internal void ReflexState(ReflexMode mode,bool active,bool unavailable)
    {
        if ((Reflex,confirmed,failed)==(mode,active,unavailable)) return;
        if (mode!=Reflex || unavailable) gameLatency=default;
        (Reflex,confirmed,failed)=(mode,active,unavailable);
        dirty=true;
    }
    readonly bool pairedWindow;
    bool generation,waiting,attached;
    int generated;
    internal bool Generate { get; private set; }
    internal int Generated=>generated;

    internal bool CanGenerate(ReconstructionSettings mode)=>stream!=null
        ? mode.Method is ReconstructionMethod.Dlss or ReconstructionMethod.Xess or ReconstructionMethod.Fsr &&
            Supports(mode) && stream.Available(viewport.Width,viewport.Height)
        : pairedWindow && catalog?.SupportsFrameGeneration(mode,adaptive:!fixedResolution)==true;

    internal void SetGeneration(bool enabled)
    {
        if (Generate==enabled) return;
        Generate=enabled;
        stream?.Request(enabled);
        waiting=enabled;
        attached=false;
        generated=0;
        dirty=true;
    }

    internal void GenerationState(bool preparing,bool ready,int extra)
    {
        if (!Generate) return;
        generated+=extra;
        if (preparing!=waiting || ready!=attached || extra>0) dirty=true;
        waiting=preparing;
        attached=ready;
    }
    internal GraphicsProfileSlot? Profile { get; }
    RayLightingSettings lighting, appliedLighting;
    string T(string en,string russian)=>ru ? russian : en;
    internal string Caption=>T("Graphics","Графика")+"   F2";
    internal bool Checking=>catalog==null;
    internal bool Visible { get; private set; }
    internal UiLayout? Layout { get; private set; }
    internal string? Focus { get; private set; }
    ReconstructionSettings choice;
    (ReconstructionSettings Mode, ReconstructionMethod Active, int Width, int Height, int OutWidth, int OutHeight, bool Loading) display;
    int edits, checks;
    bool dirty;

    internal static bool Enabled(Args args)
    {
        if (args.Get("graphics-menu") is not (null or "on" or "off"))
            throw new ArgumentException("Expected --graphics-menu on|off");
        bool paths=args.Has("dlss-module") || args.Has("fsr-module") || args.Has("xess-module");
        if (!paths && !args.Has("graphics-profile") && args.Get("graphics-menu")!="on") return false;
        if (args.Get("graphics-menu")=="off" || args.Get("method") is not ("taa" or "off") ||
            args.Has("streamline-module") || args.Has("module"))
            throw new ArgumentException("Graphics discovery starts with --method taa|off and separate standalone modules");
        if (args.Has("dlss-module")!=args.Has("app-id"))
            throw new ArgumentException("Use --dlss-module and --app-id together");
        return true;
    }

    internal GraphicsMenu(Args args,Guid project,string language,bool hasReflectors,
        ReconstructionModules? prepared=null,StreamlineOutput? stream=null)
    {
        string? File(string id)=>args.Get(id) is string s ? Path.GetFullPath(s) : null;
        Modules=prepared??new(File("dlss-module"),project,File("xess-module"),File("fsr-module"));
        ru=language=="ru";
        this.hasReflectors=hasReflectors;
        this.stream=stream;
        fixedResolution=!args.Has("gpu-budget-ms");
        pairedWindow=FrameRenderer.Backend==GraphicsBackend.Dx12 && args.Get("vsync")!="off" &&
            !args.Has("reflex") && args.Get("render-ahead") is null or "auto";
        inspectGuides=hasReflectors && Modules.HasDlss;
        if (args.Get("graphics-profile") is string directory)
            Profile=new(stream==null ? directory : Path.Combine(directory,"streamline"));
    }

    internal void Start(UiRect view)
    {
        viewport=view;
        if (catalog==null && pending==null)
        {
            pending=stream!=null
                ? Modules.ProbeStreamlineAsync(view.Width,view.Height,inspectGuides,cancellationToken:stop.Token)
                : inspectGuides
                ? Modules.ProbeWithRayReconstructionAsync(view.Width,view.Height,cancellationToken:stop.Token)
                : Modules.ProbeAsync(view.Width,view.Height,cancellationToken:stop.Token);
            checks++;
        }
    }

    internal bool Poll(UiRect view,out GraphicsProfile? restore)
    {
        restore=null;
        if (Profile?.Poll()==true) { dirty=true; return Visible; }
        if (pending?.IsCompleted!=true || Profile?.Ready==false) return Visible && dirty;
        var result=pending.GetAwaiter().GetResult();
        pending=null;
        if (result.OutputWidth==view.Width && result.OutputHeight==view.Height)
        {
            catalog=result;
            restore=Profile?.Restore(result,rays,hasReflectors,CanGenerate,SupportsReflex);
            if (Visible && !editing && restore is { } saved)
            {
                choice=saved.Mode;
                lighting=saved.Light;
                generation=saved.FrameGeneration;
                reflexChoice=saved.Reflex;
            }
        }
        else Start(view);
        Layout=null;
        return true;
    }

    bool Supports(ReconstructionSettings s)=>s.Method is ReconstructionMethod.Off or ReconstructionMethod.Taa
        ? s.Preset==ReconstructionPreset.Native : catalog?.Supports(s)==true;

    ReconstructionSettings? First(ReconstructionMethod method,ReconstructionPreset preferred)
    {
        if (method is ReconstructionMethod.Taa or ReconstructionMethod.Off) return new(method);
        if (Supports(new(method,preferred))) return new(method,preferred);
        if (Supports(new(method,ReconstructionPreset.Quality))) return new(method,ReconstructionPreset.Quality);
        if (catalog!=null)
            foreach (var item in catalog.Options)
                if (!item.Settings.RayReconstruction && item.Settings.Method==method && item.Available) return item.Settings;
        return null;
    }

    internal ReconstructionSettings Next(ReconstructionSettings current,bool quality)
    {
        if (quality && current.Method is not (ReconstructionMethod.Off or ReconstructionMethod.Taa))
        {
            var all=Enum.GetValues<ReconstructionPreset>();
            for (int i=1;i<=all.Length;i++)
            {
                var next=new ReconstructionSettings(current.Method,all[((int)current.Preset+i)%all.Length]);
                if (current.RayReconstruction)
                    next=next with { RayReconstruction=true };
                if (Supports(next)) return next;
            }
            return current;
        }
        int index=Array.IndexOf(methods,current.Method);
        for (int i=1;i<=methods.Length;i++)
        {
            var next=First(methods[(index+i)%methods.Length],ReconstructionPreset.Quality);
            if (next.HasValue) return next.Value;
        }
        return current;
    }

    internal void Toggle(ReconstructionSettings requested,RayLightingSettings light)
    {
        Visible=!Visible;
        choice=requested;
        appliedLighting=lighting=light;
        generation=Generate;
        reflexChoice=Reflex;
        latencyTab=lightingTab=editing=false;
        Focus="method"+choice.Method;
        Layout=null;
    }

    internal void Move(int direction)
    {
        dirty=true;
        if (Layout!=null) Focus=Layout.Move(Focus,direction);
    }

    internal GraphicsProfile? Choose(string action)
    {
        if (Layout==null || !Layout.Focus.Contains(action)) return null;
        if (action=="apply")
        {
            if (!Supports(choice) || Profile!=null && Checking) return null;
            var selected=new GraphicsProfile(choice,lighting) { FrameGeneration=generation && CanGenerate(choice), Reflex=reflexChoice };
            Profile?.Request(selected);
            editing=false;
            dirty=true;
            edits++;
            return selected;
        }
        dirty=true;
        Focus=action;
        if (action is not ("picture" or "lighting" or "latency")) editing=true;
        if (action is "picture" or "lighting" or "latency")
        {
            lightingTab=action=="lighting";
            latencyTab=action=="latency";
        }
        else if (action.StartsWith("reflex",StringComparison.Ordinal) && SupportsReflex)
        {
            reflexChoice=Enum.Parse<ReflexMode>(action[6..]);
            if (reflexChoice!=ReflexMode.Off) generation=false;
        }
        else if (action.StartsWith("method",StringComparison.Ordinal))
        {
            var preset=choice.Method is ReconstructionMethod.Taa or ReconstructionMethod.Off
                ? ReconstructionPreset.Quality : choice.Preset;
            var method=Enum.Parse<ReconstructionMethod>(action[6..]);
            if (method!=choice.Method) choice=First(method,preset) ?? choice;
        }
        else if (action.StartsWith("preset",StringComparison.Ordinal))
            choice=choice with { Preset=Enum.Parse<ReconstructionPreset>(action[6..]) };
        else if (action.StartsWith("shadow",StringComparison.Ordinal))
            lighting=lighting with { Shadows=Enum.Parse<RayShadowMode>(action[6..]) };
        else if (action is "screen" or "rtao")
            lighting=lighting with { Ambient=action=="rtao" };
        else if (action is "direct" or "rtgi")
            lighting=lighting with { Indirect=action=="rtgi" };
        else if (action is "matte" or "mirror")
        {
            lighting=lighting with { Reflections=action=="mirror" };
            if (!lighting.Reflections) choice=choice with { RayReconstruction=false };
        }
        else if (action=="generation" && CanGenerate(choice))
        {
            generation=!generation;
            if (generation) reflexChoice=ReflexMode.Off;
        }
        else if (action is "plain" or "guided")
            choice=choice with { RayReconstruction=action=="guided" };
        if (!CanGenerate(choice)) generation=false;
        // SDL can deliver selection and Apply together before the next paint.
        // Refresh hit bounds and focus order now, leaving GPU composition batched.
        Build(new UiRect(0,0,Layout.Width,Layout.Height),Layout.Scale);
        return null;
    }

    string Method(ReconstructionMethod m)=>m switch {
        ReconstructionMethod.Taa=>"TAA", ReconstructionMethod.Off=>T("Off","Выкл."),
        ReconstructionMethod.Dlss=>"DLSS", ReconstructionMethod.Fsr=>"FSR", _=>"XeSS"
    };

    string Quality(ReconstructionSettings s)=>s.Preset switch {
        ReconstructionPreset.Native=>s.Method==ReconstructionMethod.Dlss ? "DLAA" : "Native AA",
        ReconstructionPreset.Quality=>T("Quality","Качество"),
        ReconstructionPreset.Balanced=>T("Balanced","Баланс"),
        ReconstructionPreset.Performance=>T("Performance","Скорость"),
        ReconstructionPreset.UltraPerformance=>T("Ultra Perf.","Макс. скорость"),
        ReconstructionPreset.UltraQuality=>T("Ultra Quality","Ультра"),
        _=>T("Ultra Quality+","Ультра+")
    };

    string Name(ReconstructionSettings s)=>s.Method is ReconstructionMethod.Taa or ReconstructionMethod.Off
        ? Method(s.Method) : s.Method==ReconstructionMethod.Dlss && s.Preset==ReconstructionPreset.Native
            ? "DLAA" : Method(s.Method)+"  ·  "+Quality(s);

    const string mint="#60E4C5", ink="#0C1922", pale="#ACC4D1";
    internal bool Update(UiRect panel,float scale,ReconstructionController control,int w,int h,RayLightingSettings light)
    {
        var next=(control.Requested,control.LastFrame?.Actual ?? control.Active,w,h,
            control.OutputWidth,control.OutputHeight,control.Preparing);
        if (!dirty && Layout!=null && display==next && appliedLighting==light && Layout.Width==panel.Width && Layout.Height==panel.Height)
            return false;
        dirty=false;
        display=next;
        appliedLighting=light;
        Build(panel,scale);
        return true;
    }

    void Build(UiRect panel,float scale)
    {
        var focus=new List<string>();
        UiNode Option(string id,string label,bool selected=false,bool enabled=true)
        {
            focus.Add(id);
            string caption=selected && id is not ("apply" or "picture" or "lighting" or "latency") ? "●  "+label : label;
            return Button(id,caption,0) with { Size=15,PadX=4,Enabled=enabled,
                Fill=!enabled ? "#132530" : selected ? mint : "#1D3442",
                Color=!enabled ? "#869EAB" : selected ? ink : "#EAF3F6" };
        }
        UiNode Mode(ReconstructionMethod m)=>Option("method"+m,Method(m),choice.Method==m,
            First(m,ReconstructionPreset.Quality).HasValue);
        UiNode Row(string id,params UiNode[] nodes)=>new(id,"row") {Length=38,Gap=7,Children=nodes};
        UiNode Text(string id,string value,int length,int size=15,string color=pale,bool bold=false)=>
            Label(id,value,length,size,bold,color);
        bool builtin=choice.Method is ReconstructionMethod.Off or ReconstructionMethod.Taa;
        bool fallback=display.Active!=display.Mode.Method;
        string status=display.Loading ? T("Loading ","Загрузка ")+Method(display.Mode.Method) :
            fallback ? T("Fallback","Резервный режим")+"   ·   "+Method(display.Active) : T("Active","Сейчас")+"   ·   "+Name(display.Mode);
        if (display.Mode.RayReconstruction && !fallback && !display.Loading) status+=" RR";
        string info=Checking ? T("Checking graphics modes…","Проверяем видеокарту…") :
            choice!=display.Mode ? T("Selected","Выбрано")+"   ·   "+Name(choice) :
            catalog!.OutputWidth!=display.OutWidth || catalog.OutputHeight!=display.OutHeight
                ? T("Tested at","Проверено при")+$"   {catalog.OutputWidth} × {catalog.OutputHeight}" :
            T("Available modes","Доступно режимов")+"   "+catalog.Options.Count(o=>o.Available && !o.Settings.RayReconstruction)+" / "+catalog.Options.Count(o=>!o.Settings.RayReconstruction);
        var notice=editing ? null : Profile?.Notice(ru);
        string api=FrameRenderer.Backend switch {
            GraphicsBackend.Dx12=>"DX12", GraphicsBackend.Vulkan=>"Vulkan", GraphicsBackend.Metal=>"Metal", _=>""
        };
        var adapter=(api.Length==0 ? "" : api+" · ")+FrameRenderer.Device.Split(" / ")[0];
        if (adapter.Length>36) adapter=adapter[..34]+"…";
        UiNode presetGrid()
        {
            if (builtin) return new("explanation","column") { PadX=14,PadY=12,Fill="#132530",Radius=8,
                Children=[Text("description",choice.Method==ReconstructionMethod.Taa
                    ? T("TAA combines samples from several frames to smooth edges.",
                        "TAA сглаживает края объектов по данным нескольких кадров.")
                    : T("The scene is rendered without temporal anti-aliasing.",
                        "Сцена без временного сглаживания."),0,17) with { Wrap=true }] };
            return new("presets","grid") {Columns=2,Gap=7,Children=Enum.GetValues<ReconstructionPreset>()
                .Select(p=>choice with { Preset=p }).Where(s=>s.IsValid)
                .Select(s=>Option("preset"+s.Preset,Quality(s),choice==s,Supports(s))).ToArray()};
        }
        UiNode Section(string id,string label,params UiNode[] options)=>
            new(id,"column") { Length=56, Gap=4, Children=[
                Text(id+"Label",label,18,15,"#EAF3F6",true),
                new UiNode(id+"Options","row"){ Gap=7,Children=options }
            ] };
        UiNode[] LatencyPage()
        {
            bool preview=Reflex!=reflexChoice;
            string feedback=preview ? T("Select Apply to change mode","Нажмите «Применить» для смены") :
                failed ? T("Driver did not confirm Reflex","Нет подтверждения от драйвера") :
                Reflex==ReflexMode.Off ? T("Reflex is off","Reflex выключен") :
                confirmed ? T("Low latency confirmed","Низкая задержка подтверждена") :
                T("Waiting for the driver…","Ожидаем ответ драйвера…");
            string help=reflexChoice==ReflexMode.Boost
                ? T("Boost requests higher GPU clocks and can increase power use.",
                    "Boost запрашивает более высокие частоты видеокарты. Энергопотребление может вырасти.")
                : T("Reflex adjusts when each frame starts to reduce the time between input and rendering.",
                    "Reflex выбирает момент начала кадра, чтобы сократить задержку между вводом и отрисовкой.");
            string conflict=Generate && reflexChoice!=ReflexMode.Off
                ? T("Applying Reflex will turn off FSR Frame Generation.","При включении Reflex генерация кадров FSR отключится.")
                : T("Reflex and FSR Frame Generation cannot run together.","Reflex и генерация кадров FSR работают по отдельности.");
            string measurements=reflexChoice==ReflexMode.Off ? T("Measurement off","Замеры выключены") :
                !preview && gameLatency is { Samples:>0, MedianMs:double median, P95Ms:double tail }
                    ? T(FormattableString.Invariant($"Median {median:F1} ms   ·   P95 {tail:F1} ms"),
                        FormattableString.Invariant($"Медиана {median:F1} мс   ·   P95 {tail:F1} мс").Replace('.',','))
                    : T("No gameplay samples yet","Пока нет игровых замеров");
            return [
                Section("lowLatency","NVIDIA Reflex",
                    Option("reflexOff",T("Off","Выкл."),reflexChoice==ReflexMode.Off),
                    Option("reflexOn",T("On","Вкл."),reflexChoice==ReflexMode.On),
                    Option("reflexBoost","Boost",reflexChoice==ReflexMode.Boost)),
                Text("driver",feedback,26,15,preview || failed ? "#FFD092" : confirmed ? mint : pale,true),
                new UiNode("statistics","column") { Length=78,Gap=3,PadX=10,PadY=10,Fill="#132530",Radius=8,
                    Children=[
                        Text("scope",T("Simulation to GPU completion","От старта симуляции до конца рендера"),25,14),
                        Text("delay",measurements,0,15,"#EAF3F6",true)
                    ] },
                Text("description",help,85,16) with { Wrap=true },
                Text("conflict",conflict,0,15,Generate ? "#FFD092" : pale) with { Wrap=true },
                Text("saved",notice ?? "",28,15,"#FFD092")
            ];
        }
        UiNode[] LightPage()
        {
            string off=T("Off","Выкл."), on=T("On","Вкл.");
            bool canReflect=rays && hasReflectors;
            bool guided=choice.RayReconstruction;
            bool canGuide=canReflect && lighting.Reflections &&
                choice.Method==ReconstructionMethod.Dlss && Supports(choice with { RayReconstruction=true });
            string hint=!rays ? T("This device does not support ray tracing.","Видеокарта не поддерживает трассировку лучей.") :
                !hasReflectors ? T("This scene has no reflective materials.","В сцене нет отражающих материалов.") :
                Checking ? T("Checking graphics modes…","Проверяем видеокарту…") :
                First(ReconstructionMethod.Dlss,ReconstructionPreset.Quality)==null ?
                    T("Ray Reconstruction requires the NVIDIA DLSS module.","Для Ray Reconstruction нужен модуль NVIDIA DLSS.") :
                choice.Method!=ReconstructionMethod.Dlss ?
                    T("Select DLSS or DLAA on the Image tab for Ray Reconstruction.","Для Ray Reconstruction выберите DLSS или DLAA на вкладке «Изображение».") :
                !lighting.Reflections ? T("Enable reflections for Ray Reconstruction.","Для Ray Reconstruction включите отражения.") :
                !canGuide ? T("This module or preset lacks Ray Reconstruction.","Этот модуль или пресет не поддерживает Ray Reconstruction.") :
                T("Ray Reconstruction uses depth and material data to restore reflections.",
                    "Ray Reconstruction восстанавливает отражения по глубине и материалам.");
            UiNode Shadow(RayShadowMode mode,string label)=>Option("shadow"+mode,label,
                lighting.Shadows==mode,mode==RayShadowMode.Off || rays);
            return [
                Section("sun",T("Sun shadows","Тени от солнца"),
                    Shadow(RayShadowMode.Off,T("Raster","Обычные")),
                    Shadow(RayShadowMode.Hard,T("Hard","Чёткие")),
                    Shadow(RayShadowMode.Soft,T("Soft","Мягкие"))),
                Section("ambient",T("Ambient occlusion","Контактные тени"),
                    Option("screen",T("Screen space","Экранные"),!lighting.Ambient),
                    Option("rtao","RTAO",lighting.Ambient,rays)),
                Section("bounce",T("Indirect lighting","Непрямой свет"),
                    Option("direct",off,!lighting.Indirect),
                    Option("rtgi","RTGI",lighting.Indirect,rays)),
                Section("reflections",T("Ray-traced reflections","Лучевые отражения"),
                    Option("matte",off,!lighting.Reflections),
                    Option("mirror",on,lighting.Reflections,canReflect)),
                Section("reconstruction","DLSS Ray Reconstruction",
                    Option("plain",off,!guided), Option("guided",on,guided,canGuide)),
                Text("hint",notice ?? hint,0,14,notice!=null ? "#FFD092" : pale) with { Wrap=true }
            ];
        }
        bool canGenerate=CanGenerate(choice);
        bool showGeneration=canGenerate || Generate;
        string frameInfo=waiting ? T("Preparing…","Подготовка…") :
            stream?.Live?.GenerationSuspended==true ? T("Paused • low VRAM","Пауза • мало видеопамяти") :
            stream?.Live?.Last.Status is >0 ? T("Check DLSS Frame Generation","Ошибка генерации DLSS") :
            !attached ? T("Frame generation unavailable","Генерация недоступна") :
            generated==0 && stream!=null ? T("No extra frames reported","Доп. кадры не подтверждены") :
            generated==0 ? T("Waiting for motion","Ожидание движения") :
            T("Extra frames","Добавлено кадров")+"   "+generated;
        if (generation && canGenerate)
            info=Reflex!=ReflexMode.Off ? T("Turns off Reflex","Отключит Reflex") :
                Generate && choice==display.Mode ? frameInfo :
                stream!=null ? T("Uses NVIDIA Reflex","Использует NVIDIA Reflex") : T("Requires VSync","Требуется VSync");
        UiNode[] PicturePage()=>[
            Text("method",T("Reconstruction","Сглаживание и масштаб"),23,16,"#EAF3F6",true),
            Row("builtin",Mode(ReconstructionMethod.Taa),Mode(ReconstructionMethod.Off)),
            Row("vendor",Mode(ReconstructionMethod.Dlss),Mode(ReconstructionMethod.Fsr),Mode(ReconstructionMethod.Xess)),
            Text("quality",T("Quality","Качество"),23,16,"#EAF3F6",true),
            presetGrid(),
            .. (showGeneration ? new[]{Row("generationRow",
                Option("generation",(stream!=null ? T("DLSS Frame Generation","Генерация кадров DLSS") :
                    T("FSR Frame Generation","Генерация кадров FSR"))+"   ·   "+
                    (generation ? T("On","Вкл.") : T("Off","Выкл.")),generation,canGenerate))}
                : Array.Empty<UiNode>()),
            Text("info",notice ?? info,30,15,Checking || notice!=null ? "#FFD092" : pale)
        ];
        var candidate=new GraphicsProfile(choice,lighting) { FrameGeneration=generation && canGenerate, Reflex=reflexChoice };
        bool changed=failed || reflexChoice!=Reflex || choice!=display.Mode || lighting!=appliedLighting || candidate.FrameGeneration!=Generate ||
            Profile?.Changed(candidate)==true;
        bool canApply=(changed || fallback && !display.Loading) && Supports(choice) && (Profile==null || !Checking);
        var root=new UiNode("graphics","column") { PadX=17,PadY=17,Gap=10,Fill=ink,Radius=10,
            Children=[
                Row("tabs",[
                    Option("picture",T("Image",SupportsReflex ? "Экран" : "Изображение"),!lightingTab && !latencyTab),
                    Option("lighting",T("Lighting",SupportsReflex ? "Свет" : "Освещение"),lightingTab),
                    .. (SupportsReflex ? new[]{Option("latency","Reflex",latencyTab)} : Array.Empty<UiNode>())
                ]) with { Length=34 },
                Text("device",adapter,22,16),
                new UiNode("live","column") { Length=66,Gap=3,PadX=12,PadY=8,Fill="#132F35",Radius=8,
                    Children=[Text("mode",status,25,17,fallback ? "#FFD092" : mint,true),
                        Text("size",$"{display.Width} × {display.Height}   →   {display.OutWidth} × {display.OutHeight}",0,15)] },
                .. (latencyTab ? LatencyPage() : lightingTab ? LightPage() : PicturePage()),
                Row("footer",Option("back",T("Back","Назад")+"   Esc"),
                    Option("apply",T("Apply","Применить"),true,canApply))
            ]};
        Layout=new UiLayout(new(1,[],root),panel.Width,panel.Height,scale,new Dictionary<string,string>(),
            key=>key,new Dictionary<string,UiNode>(),focus);
        if (!Layout.Focus.Contains(Focus)) Focus=Layout.Focus.First();
    }

    internal object Report(ReconstructionSettings current)=>new {backend=FrameRenderer.Backend.ToString(),checks,edits,checking=Checking,profile=Profile?.Report(),width=catalog?.OutputWidth,
        height=catalog?.OutputHeight,rays,hasReflectors,fixedResolution,
        reflex=new { supported=SupportsReflex,selected=Reflex.ToString(),confirmed,failed,gameLatency },
        frameGeneration=new { provider=stream==null ? "FSR" : "DLSS",supported=CanGenerate(current),enabled=Generate,waiting,attached,generated },
        guided=catalog?.Options.Where(o=>o.Settings.RayReconstruction).Select(o=>new {
            preset=o.Settings.Preset.ToString(),state=o.Availability.ToString(),generation=CanGenerate(o.Settings),o.Reason}),
        options=catalog?.Options.Where(o=>!o.Settings.RayReconstruction).Select(o=>new {method=o.Settings.Method.ToString(),
            preset=o.Settings.Preset.ToString(),state=o.Availability.ToString(),generation=CanGenerate(o.Settings),o.RenderWidth,o.RenderHeight,o.Reason})};

    public void Dispose()
    {
        stop.Cancel();
        try { pending?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Dispose(); Profile?.Close(); }
    }
}
