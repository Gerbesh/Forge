using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace Forge;

// Windows builds are self-contained. Names below are engine constants, never
// paths supplied by a save, player argument, working directory or manifest.
internal static class WindowsGraphics
{
    internal sealed record Package(Guid AppId, int MotionSamples, Dictionary<string,string> Files);
    sealed record Provider(string Name,string[] Files,string? Optional=null);
    static readonly Provider[] providers=[
        new("dlss",["ForgeDlss.dll","nvngx_dlss.dll"],"nvngx_dlssd.dll"),
        new("fsr",["ForgeFsr.dll","amd_fidelityfx_loader_dx12.dll","amd_fidelityfx_upscaler_dx12.dll"],
            "amd_fidelityfx_framegeneration_dx12.dll"),
        new("xess",["ForgeXess.dll","libxess.dll"]),
        new("dxc",["dxcompiler.dll","dxil.dll"])
    ];

    static string DirectoryFor(string root,Provider p)=>Path.Combine(root,"runtimes","graphics",p.Name);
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
        if (!enabled)
        {
            if (args.Has("dlss-module") || args.Has("app-id") || args.Has("xess-module") ||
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
        if (args.Has("app-id")!=args.Has("dlss-module") ||
            args.Has("dlss-module") && (!Guid.TryParse(args.Get("app-id"),out app) || app==Guid.Empty))
            throw new ArgumentException("Expected --dlss-module and a stable --app-id GUID together");
        var plan=new List<(Provider Provider,string File,string Source)>();
        foreach (var p in providers)
        {
            bool compiler=p.Name=="dxc";
            if (args.Get(compiler ? "dxc-dir" : p.Name+"-module") is not string source) continue;
            source=Path.GetFullPath(source);
            if (!compiler && !Path.GetFileName(source).Equals(p.Files[0],StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Expected a path to "+p.Files[0]);
            string dir=compiler ? source : Path.GetDirectoryName(source)!;
            foreach (string file in p.Files.Append(p.Optional).OfType<string>())
            {
                string path=Path.Combine(dir,file);
                if (file==p.Optional && !File.Exists(path)) continue;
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
                files.Add(file,Digest(dest));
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
            foreach (string name in provider.Files.Append(provider.Optional).OfType<string>())
            {
                string file=Path.Combine(dir,name);
                if (name==provider.Optional && !package.Files.ContainsKey(name) && !File.Exists(file)) continue;
                if (!package.Files.TryGetValue(name,out var expected) ||
                    (File.GetAttributes(file) & FileAttributes.ReparsePoint)!=0 || Digest(file)!=expected)
                    return false;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal sealed record Options(Args Args,bool PreferDx12);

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
        bool dx12=false;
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
                    dx12=true;
                }
                continue;
            }
            if (p.Name=="dlss")
            {
                if (package.AppId==Guid.Empty) continue;
                options.AddRange(["--app-id",package.AppId.ToString()]);
            }
            options.AddRange(["--"+p.Name+"-module",Path.Combine(dir,p.Files[0])]);
            dx12=true;
        }
        return new(new Args(options.ToArray()),dx12 && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WGPU_BACKEND")));
    }
#endif
}
