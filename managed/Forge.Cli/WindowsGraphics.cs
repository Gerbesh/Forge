using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace Forge;

// Windows builds are self-contained. Names below are engine constants, never
// paths supplied by a save, player argument, working directory or manifest.
internal static class WindowsGraphics
{
    internal sealed record Package(Guid AppId, int MotionSamples, Dictionary<string,string> Files);
    sealed record Provider(string Name,string[] Files,params string[] Optional);
    static readonly Provider[] providers=[
        new("streamline",["ForgeStreamline.dll","sl.interposer.dll","sl.common.dll","sl.pcl.dll","sl.reflex.dll",
            "sl.dlss_g.dll","nvngx_dlssg.dll","sl.dlss.dll","nvngx_dlss.dll"],"sl.dlss_d.dll","nvngx_dlssd.dll"),
        new("dlss",["ForgeDlss.dll","nvngx_dlss.dll"],"nvngx_dlssd.dll"),
        new("vulkan-dlss",["ForgeDlssVulkan.dll","nvngx_dlss.dll"],"nvngx_dlssd.dll"),
        new("fsr",["ForgeFsr.dll","amd_fidelityfx_loader_dx12.dll","amd_fidelityfx_upscaler_dx12.dll"],
            "amd_fidelityfx_framegeneration_dx12.dll"),
        new("xess",["ForgeXess.dll","libxess.dll"]),
        new("vulkan-xess",["ForgeXessVulkan.dll","libxess.dll","XeSS-LICENSE.txt"]),
        new("reflex",["ForgeReflex.dll","NVAPI-License.txt"]),
        new("dxc",["dxcompiler.dll","dxil.dll"])
    ];

    static string DirectoryFor(string root,Provider p)=>Path.Combine(root,"runtimes","graphics",p.Name);
    // Vulkan and DX12 bridges ship identically named companions. Preserve the
    // original manifest keys for existing DX12 packages.
    static string Key(Provider p,string file)=>Vulkan(p.Name) || p.Name=="streamline" ? p.Name+"/"+file : file;
    static bool Vulkan(string name)=>name.StartsWith("vulkan-",StringComparison.Ordinal);
    static string Digest(string file)
    {
        using var stream=File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

#if !PLAYER
    internal static Func<string,object>? Select(Project project,Args args)
    {
        if (args.Get("graphics-menu") is not (null or "on" or "off"))
            throw new ArgumentException("Expected --graphics-menu on|off");
        bool enabled=args.Get("graphics-menu")=="on";
        bool nvidia=args.Has("streamline-module") || args.Has("dlss-module") || args.Has("vulkan-dlss-module");
        if (!enabled)
        {
            if (nvidia || args.Has("app-id") || args.Has("xess-module") || args.Has("vulkan-xess-module") || args.Has("reflex-module") ||
                args.Has("fsr-module") || args.Has("dxc-dir") || args.Has("motion-samples"))
                throw new ArgumentException("Enable --graphics-menu on to package graphics modules");
            return null;
        }
        var game=project.Create();
        if (args.Has("dev") || game.Flat)
            throw new ArgumentException("The Windows graphics menu requires a 3D player build");
        int samples=args.Int("motion-samples",1);
        if (samples is <1 or >8 || samples>1 && game is not ISampledScene)
            throw new ArgumentException("Expected 1..8 motion samples and ISampledScene for intermediate poses");
        Guid app=default;
        if (args.Has("app-id")!=nvidia ||
            nvidia && (!Guid.TryParse(args.Get("app-id"),out app) || app==Guid.Empty))
            throw new ArgumentException("Specify a stable --app-id GUID with a DLSS or Streamline module");
        var plan=new List<(Provider Provider,string File,string Source)>();
        foreach (var p in providers)
        {
            bool compiler=p.Name=="dxc";
            if (args.Get(compiler ? "dxc-dir" : p.Name+"-module") is not string source) continue;
            source=Path.GetFullPath(source);
            if (!compiler && !Path.GetFileName(source).Equals(p.Files[0],StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Expected a path to "+p.Files[0]);
            string dir=compiler ? source : Path.GetDirectoryName(source)!;
            // The guided runtime is a unit. Never package just one half.
            bool optional=p.Optional.Any(f=>File.Exists(Path.Combine(dir,f)));
            foreach (string file in optional ? p.Files.Concat(p.Optional) : p.Files)
            {
                string path=Path.Combine(dir,file);
                if (!File.Exists(path) || new FileInfo(path).Length==0)
                    throw new FileNotFoundException("Missing graphics runtime: "+file);
                plan.Add((p,file,path));
            }
        }
        return root=>
        {
            var files=new Dictionary<string,string>();
            foreach (var (provider,file,source) in plan)
            {
                string dir=DirectoryFor(root,provider);
                Directory.CreateDirectory(dir);
                string dest=Path.Combine(dir,file);
                File.Copy(source,dest);
                files.Add(Key(provider,file),Digest(dest));
            }
            return new Package(app,samples,files);
        };
    }
#else
    static bool Complete(Provider provider,Package package)
    {
        try
        {
            string dir=DirectoryFor(Project.Home,provider);
            bool optional=provider.Optional.Any(name=>
                package.Files.ContainsKey(Key(provider,name)) || File.Exists(Path.Combine(dir,name)));
            // Streamline discovers plugins in this directory. Reject additions as
            // well as replaced, partial or missing libraries before loading any.
            if (provider.Name=="streamline" &&
                ((File.GetAttributes(dir) & FileAttributes.ReparsePoint)!=0 ||
                 Directory.EnumerateFiles(dir,"*.dll").Any(file=>
                     !provider.Files.Contains(Path.GetFileName(file)) && !provider.Optional.Contains(Path.GetFileName(file)))))
                return false;
            foreach (string name in optional ? provider.Files.Concat(provider.Optional) : provider.Files)
            {
                string file=Path.Combine(dir,name);
                string key=Key(provider,name);
                if (!package.Files.TryGetValue(key,out var expected) ||
                    (File.GetAttributes(file) & FileAttributes.ReparsePoint)!=0 || Digest(file)!=expected)
                    return false;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal sealed record Options(Args Args,string? PreferredBackend,string? Reflex,
        string? Streamline,Guid ProjectId,Func<GraphicsBackend,bool,ReconstructionModules> Modules);

    internal static Options? Open(Project project,string? save)
    {
        string path=Path.Combine(Project.Home,"build.json");
        if (!File.Exists(path)) return null;
        using var build=JsonDocument.Parse(File.ReadAllBytes(path));
        var info=build.RootElement;
        if (!info.TryGetProperty("graphics",out var graphics) || graphics.ValueKind==JsonValueKind.Null)
            return null;
        if (info.GetProperty("contract").GetString()!=project.Contract ||
            info.GetProperty("project").GetString()!=project.Id || info.GetProperty("development").GetBoolean())
            throw new InvalidDataException("Game files do not match the graphics build");
        var package=graphics.Deserialize<Package>(Wire.Json);
        if (package?.Files==null) throw new InvalidDataException("Invalid graphics package");
        if (package.MotionSamples is <1 or >8 || package.MotionSamples>1 && project.Create() is not ISampledScene)
            throw new InvalidDataException("Invalid motion sample count");
        var options=new List<string>{"play","--method","taa","--graphics-menu","on",
            "--motion-samples",package.MotionSamples.ToString()};
        string data=save!=null ? Path.GetDirectoryName(save)! :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Forge","games",Check.Id(project.Id));
        options.AddRange(["--graphics-profile",Path.Combine(data,"graphics")]);
        var modules=new Dictionary<string,string>();
        bool compiler=false;
        foreach (var p in providers)
        {
            if (!Complete(p,package)) continue;
            string dir=DirectoryFor(Project.Home,p);
            if (p.Name=="dxc")
            {
                // Keep both libraries resident for wgpu's device lifetime.
                if (NativeLibrary.TryLoad(Path.Combine(dir,"dxil.dll"),out _) &&
                    NativeLibrary.TryLoad(Path.Combine(dir,"dxcompiler.dll"),out _))
                {
                    Environment.SetEnvironmentVariable("WGPU_DX12_COMPILER","dxc");
                    compiler=true;
                }
                continue;
            }
            if (package.AppId==Guid.Empty && p.Name is "dlss" or "vulkan-dlss" or "streamline") continue;
            modules.Add(p.Name,Path.Combine(dir,p.Files[0]));
        }

        // Bind only after wgpu has chosen a device, including a fallback.
        ReconstructionModules Resolve(GraphicsBackend backend,bool external)=>backend switch {
            GraphicsBackend.Vulkan=>new(modules.GetValueOrDefault("vulkan-dlss"),package.AppId,
                modules.GetValueOrDefault("vulkan-xess")),
            GraphicsBackend.Dx12=>new(modules.GetValueOrDefault(external ? "streamline" : "dlss"),package.AppId,
                modules.GetValueOrDefault("xess"),modules.GetValueOrDefault("fsr")),
            _=>new()
        };
        string? preferred=null;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WGPU_BACKEND")))
        {
            if (modules.Keys.Any(name=>!Vulkan(name))) preferred="dx12";
            else if (modules.Keys.Any(Vulkan)) preferred="vulkan";
            else if (compiler) preferred="dx12";
        }
        return new(new Args(options.ToArray()),preferred,modules.GetValueOrDefault("reflex"),
            modules.GetValueOrDefault("streamline"),package.AppId,Resolve);
    }
#endif
}
