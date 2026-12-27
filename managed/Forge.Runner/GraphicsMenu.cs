using Forge.UI;
using static Forge.WindowUi;

namespace Forge;

// Alternative to the single-provider command line. The first scene always
// uses TAA or Off while the standalone recorders are probed on the device.
internal sealed class GraphicsMenu : IDisposable
{
    static readonly ReconstructionMethod[] methods=[ReconstructionMethod.Taa,ReconstructionMethod.Dlss,
        ReconstructionMethod.Fsr,ReconstructionMethod.Xess,ReconstructionMethod.Off];
    internal readonly ReconstructionModules Modules;
    readonly CancellationTokenSource stop=new();
    Task<ReconstructionCatalog>? pending;
    ReconstructionCatalog? catalog;
    readonly bool ru;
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
        if (!paths && args.Get("graphics-menu")!="on") return false;
        if (args.Get("graphics-menu")=="off" || args.Get("method") is not ("taa" or "off") ||
            args.Has("streamline-module") || args.Has("module"))
            throw new ArgumentException("Graphics discovery starts with --method taa|off and separate standalone modules");
        if (args.Has("dlss-module")!=args.Has("app-id"))
            throw new ArgumentException("Use --dlss-module and --app-id together");
        return true;
    }

    internal GraphicsMenu(Args args,Guid project,string language)
    {
        string? File(string id)=>args.Get(id) is string s ? Path.GetFullPath(s) : null;
        Modules=new(File("dlss-module"),project,File("xess-module"),File("fsr-module"));
        ru=language=="ru";
    }

    internal void Start(UiRect view)
    {
        if (catalog==null && pending==null)
        {
            pending=Modules.ProbeAsync(view.Width,view.Height,cancellationToken:stop.Token);
            checks++;
        }
    }

    internal bool Poll(UiRect view)
    {
        if (pending?.IsCompleted!=true) return false;
        var result=pending.GetAwaiter().GetResult();
        pending=null;
        if (result.OutputWidth==view.Width && result.OutputHeight==view.Height) catalog=result;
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
                if (item.Settings.Method==method && item.Available) return item.Settings;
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

    internal void Toggle(ReconstructionSettings requested)
    {
        Visible=!Visible;
        choice=requested;
        Focus="method"+choice.Method;
        Layout=null;
    }

    internal void Move(int direction)
    {
        dirty=true;
        if (Layout!=null) Focus=Layout.Move(Focus,direction);
    }

    internal ReconstructionSettings? Choose(string action)
    {
        if (Layout==null || !Layout.Focus.Contains(action)) return null;
        if (action=="apply")
        {
            if (!Supports(choice)) return null;
            edits++;
            return choice;
        }
        dirty=true;
        Focus=action;
        if (action.StartsWith("method",StringComparison.Ordinal))
        {
            var preset=choice.Method is ReconstructionMethod.Taa or ReconstructionMethod.Off
                ? ReconstructionPreset.Quality : choice.Preset;
            choice=First(Enum.Parse<ReconstructionMethod>(action[6..]),preset) ?? choice;
        }
        else if (action.StartsWith("preset",StringComparison.Ordinal))
            choice=choice with { Preset=Enum.Parse<ReconstructionPreset>(action[6..]) };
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
    internal bool Update(UiRect panel,float scale,ReconstructionController control,int w,int h)
    {
        var next=(control.Requested,control.Active,w,h,control.OutputWidth,control.OutputHeight,control.Preparing);
        if (!dirty && Layout!=null && display==next && Layout.Width==panel.Width && Layout.Height==panel.Height)
            return false;
        dirty=false;
        display=next;
        Build(panel,scale);
        return true;
    }

    void Build(UiRect panel,float scale)
    {
        var focus=new List<string>();
        UiNode Option(string id,string label,bool selected=false,bool enabled=true)
        {
            focus.Add(id);
            string caption=selected && id!="apply" ? "●  "+label : label;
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
            fallback ? T("Fallback to TAA","Резервный режим TAA") : T("Active","Сейчас")+"   ·   "+Name(display.Mode);
        string info=Checking ? T("Checking graphics modes…","Проверяем видеокарту…") :
            choice!=display.Mode ? T("Selected","Выбрано")+"   ·   "+Name(choice) :
            catalog!.OutputWidth!=display.OutWidth || catalog.OutputHeight!=display.OutHeight
                ? T("Tested at","Проверено при")+$"   {catalog.OutputWidth} × {catalog.OutputHeight}" :
            T("Available modes","Доступно режимов")+"   "+catalog.Options.Count(o=>o.Available)+" / "+catalog.Options.Count;
        var adapter=FrameRenderer.Device.Split(" / ")[0];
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
                .Select(p=>new ReconstructionSettings(choice.Method,p)).Where(s=>s.IsValid)
                .Select(s=>Option("preset"+s.Preset,Quality(s),choice==s,Supports(s))).ToArray()};
        }
        var root=new UiNode("graphics","column") { PadX=17,PadY=17,Gap=10,Fill=ink,Radius=10,
            Children=[
                Text("heading",T("Graphics","Графика"),34,24,"#EAF3F6",true),
                Text("device",adapter,22,16),
                new UiNode("live","column") { Length=66,Gap=3,PadX=12,PadY=8,Fill="#132F35",Radius=8,
                    Children=[Text("mode",status,25,17,fallback ? "#FFD092" : mint,true),
                        Text("size",$"{display.Width} × {display.Height}   →   {display.OutWidth} × {display.OutHeight}",0,15)] },
                Text("method",T("Reconstruction","Сглаживание и масштаб"),23,16,"#EAF3F6",true),
                Row("builtin",Mode(ReconstructionMethod.Taa),Mode(ReconstructionMethod.Off)),
                Row("vendor",Mode(ReconstructionMethod.Dlss),Mode(ReconstructionMethod.Fsr),Mode(ReconstructionMethod.Xess)),
                Text("quality",T("Quality","Качество"),23,16,"#EAF3F6",true),
                presetGrid(),
                Text("info",info,30,15,Checking ? "#FFD092" : pale),
                Row("footer",Option("back",T("Back","Назад")+"   Esc"),
                    Option("apply",T("Apply","Применить"),true,(choice!=display.Mode || fallback && !display.Loading) && Supports(choice)))
            ]};
        Layout=new UiLayout(new(1,[],root),panel.Width,panel.Height,scale,new Dictionary<string,string>(),
            key=>key,new Dictionary<string,UiNode>(),focus);
        if (!Layout.Focus.Contains(Focus)) Focus=Layout.Focus.First();
    }

    internal object Report()=>new {checks,edits,checking=Checking,width=catalog?.OutputWidth,
        height=catalog?.OutputHeight,options=catalog?.Options.Select(o=>new {method=o.Settings.Method.ToString(),
            preset=o.Settings.Preset.ToString(),state=o.Availability.ToString(),o.RenderWidth,o.RenderHeight,o.Reason})};

    public void Dispose()
    {
        stop.Cancel();
        try { pending?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Dispose(); }
    }
}
