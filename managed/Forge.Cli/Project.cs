using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;

namespace Forge;

internal static class Check
{
    internal static string Id(string s, int max = 96)
    {
        if (s.Length < 1 || s.Length > max || s.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')) throw new ArgumentException("Expected letters, numbers, - or _");
        return s;
    }
}
internal sealed class Project : IDisposable
{
    internal static readonly string Home = AppContext.BaseDirectory;
    public string Root { get; }
    public string Id { get; }
    public string Contract { get; }
    public string Version { get; }
    public int Hz { get; }
    public int Seed { get; }
    public Func<IGame> Create { get; }
    public string Module { get; }
    internal StudioDesign Design { get; }
    readonly AssemblyLoadContext moduleContext = new("Forge.Game", isCollectible: true);
    public void Dispose() => moduleContext.Unload();
    public static IReadOnlyList<string> ContentFolders => ResourceGraph.RuntimeAreas;
    public static string Default => File.Exists("game.toml") ? Directory.GetCurrentDirectory() :
        File.Exists(Path.Combine(Home, "game.toml")) ? Home :
        Directory.Exists(Path.Combine(Home, "..", "..", "samples", "depot")) ? Path.GetFullPath(Path.Combine(Home, "..", "..", "samples", "depot")) :
        Path.Combine(Home, "templates", "depot");
    internal static void Copy(string from, string to, Func<string, bool>? include = null)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from))
        {
            if (!Diagnostics.IsLocalReport(f) && (include is null || include(f))) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        }
        foreach (var d in Directory.EnumerateDirectories(from))
        {
            if (Path.GetFileName(d) is ".git" or "obj" or "bin" or "dist" or ".forge" || File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint)) continue;
            Copy(d, Path.Combine(to, Path.GetFileName(d)), include);
        }
    }
    public static object Scaffold(string target, string template = "depot")
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var source = Path.Combine(Home, "templates", Check.Id(template));
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("Use the Forge SDK distribution to create a project.");
        if (path.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a destination outside the template.");
        var name = Check.Id(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)));
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Destination exists. Refusing to overwrite.");
        var temp = path + "-" + Guid.NewGuid().ToString("N");
        Copy(source, temp);
        var manifest = Path.Combine(temp, "game.toml");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace($"id = \"{template}\"", $"id = \"{name}\""));
        // A Windows reader may still hold the staged directory without delete sharing.
        // Retry only the atomic rename. Never copy into a destination created by a competing process.
        for (int attempt=0;;attempt++)
        {
            try { Directory.Move(temp,path); break; }
            catch (Exception e) when (OperatingSystem.IsWindows() && attempt<8
                && e is IOException or UnauthorizedAccessException && (e.HResult & 0xffff) is 5 or 32 or 33
                && Directory.Exists(temp) && !Directory.Exists(path) && !File.Exists(path))
            {
                Thread.Sleep(Math.Min(20 << attempt,320));
            }
        }
        return new { project = path, id = name };
    }
    public Project(string root, Preferences? options = null)
    {
        Root = Path.GetFullPath(root);
        Design = new StudioDesign(Root, options ?? new());
        string text = File.ReadAllText(Path.Combine(Root, "game.toml"));
        using var kernel = new Kernel();
        var config = kernel.Call(new { op = "manifest", source = text });
        Id = config.GetProperty("id").GetString()!;
        Version = config.GetProperty("version").GetString()!;
        Hz = config.GetProperty("ticks_per_second").GetInt32();
        Seed = config.GetProperty("seed").GetInt32();
        Module = Path.Combine(Root, "Game.dll");
#if !PLAYER
        if (File.Exists(Path.Combine(Root, "Game.csproj"))) Module = CompileModule();
#endif
        byte[] binary = File.ReadAllBytes(Module);
        var identity = new StringBuilder(text).Append(Wire.Digest(binary));
        foreach (var library in new[] { "Forge.SDK.dll", Native("core"), Native("renderer"), Native("modules") })
            identity.Append(Wire.Digest(File.ReadAllBytes(Path.Combine(Home, library))));
        foreach (string area in ContentFolders)
        {
            string d = Path.Combine(Root, area);
            if (!Directory.Exists(d)) continue;
            foreach (string f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                if (!Diagnostics.IsLocalReport(f)) identity.Append(Path.GetRelativePath(Root, f)).Append(Wire.Digest(File.ReadAllBytes(f)));
        }
        Contract = Wire.Digest(Encoding.UTF8.GetBytes(identity.ToString()));
        using var moduleStream = new MemoryStream(binary, false);
        Type entry = moduleContext.LoadFromStream(moduleStream).GetType(config.GetProperty("entry").GetString()!, true)!;
        if (!typeof(IGame).IsAssignableFrom(entry)) throw new InvalidDataException("Entry does not implement Forge.IGame");
        Create = () => { var instance = (IGame)Activator.CreateInstance(entry)!; instance.Configure(Design.Content); return instance; };
    }
    internal static string Native(string crate) => OperatingSystem.IsWindows() ? $"forge_{crate}.dll"
        : $"libforge_{crate}." + (OperatingSystem.IsMacOS() ? "dylib" : "so");
#if !PLAYER
    // All module builds of this source tree share the MSBuild obj directory.
    // Concurrent readers wait for the owner and then check the artifact again.
    static FileStream CompileGate(string directory)
    {
        var wait = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(Path.Combine(directory, "compile.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when ((OperatingSystem.IsWindows() ? (e.HResult & 65535) is 32 or 33
                : (e.HResult & 65535) is 11 or 35) && wait.Elapsed.TotalSeconds < 60)
            { Thread.Sleep(60); }
        }
    }
    string CompileModule()
    {
        string api = Path.Combine(Home, "Forge.SDK.dll");
        string code = Path.Combine(Root, "code");
        string Stamp()
        {
            var files = Directory.EnumerateFiles(code, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                .Append(Path.Combine(Root, "Game.csproj")).Append(api);
            return Wire.Digest(Encoding.UTF8.GetBytes(string.Join(",", files.Select(f => Path.GetRelativePath(Root, f) + Wire.Digest(File.ReadAllBytes(f))))));
        }
        string stamp = Stamp();
        string dir = Path.Combine(Root, ".forge", "modules", stamp[..16]);
        string output = Path.Combine(dir, "Game.dll");
        if (File.Exists(output)) return output;
        Directory.CreateDirectory(dir);
        using var gate = CompileGate(Path.GetDirectoryName(dir)!);
        if (!File.Exists(output))
        {
            var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Root, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "build", "Game.csproj", "--nologo", "-c", "Release", "-v:q", "-p:NuGetAudit=false", "-p:ForgeSdk=" + api, "-o", Path.Combine(dir, "build") }) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            var log = proc.StandardOutput.ReadToEndAsync(); var err = proc.StandardError.ReadToEndAsync();
            proc.WaitForExit();
            if (proc.ExitCode != 0) throw new InvalidDataException(log.Result + err.Result);
            if (stamp != Stamp()) throw new IOException("Game sources changed during compilation. Retry with a consistent revision.");
            Wire.Atomic(output, File.ReadAllBytes(Path.Combine(dir, "build", "Game.dll")));
        }
        return output;
    }
    internal static Dictionary<string, byte[]> ReadNotices(string from, string exe)
    {
        var folder = Path.Combine(from, "notices");
        var index = File.ReadAllBytes(Path.Combine(folder, "components.json"));
        using var doc = JsonDocument.Parse(index);
        var root = doc.RootElement;
        var deps = File.ReadAllBytes(Path.Combine(from, Path.ChangeExtension(exe, ".deps.json")));
        if (root.GetProperty("schema").GetString() != "forge.notices.v1" ||
            root.GetProperty("target").GetString() != "x86_64-pc-windows-msvc" ||
            !Wire.Digest(deps).Equals(root.GetProperty("depsSha256").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Rebuild the runtime and its notice index together.");
        var files = root.GetProperty("files");
        string[] required = ["Forge-LICENSE.txt", "RUST-NOTICES.txt", "rust-dependencies.json",
            "microsoft.netcore.app.runtime.win-x64-LICENSE.TXT",
            "microsoft.netcore.app.runtime.win-x64-THIRD-PARTY-NOTICES.TXT",
            "microsoft.windowsdesktop.app.runtime.win-x64-LICENSE"];
        if (files.EnumerateObject().Count() != required.Length ||
            Directory.EnumerateFileSystemEntries(folder).Count() != required.Length + 1)
            throw new InvalidDataException("Unexpected files in the notice directory.");
        var result = new Dictionary<string, byte[]> { ["components.json"] = index };
        foreach (var name in required)
        {
            var bytes = File.ReadAllBytes(Path.Combine(folder, name));
            if (bytes.Length == 0 || !files.TryGetProperty(name, out var sha) ||
                !Wire.Digest(bytes).Equals(sha.GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Missing or invalid notice {name}.");
            result.Add(name, bytes);
        }
        return result;
    }
    public object Package(bool development)
    {
        string from = development ? Home : Path.GetFullPath(Path.Combine(Home, "..", "player"));
        string exe = development ? "forge.exe" : "ForgePlayer.exe";
        if (!File.Exists(Path.Combine(from, exe))) throw new FileNotFoundException("Build the player using python tools/build.py --player");
        var notices = ReadNotices(from, exe);
        string parent = Path.Combine(Root, "dist", development ? "dev" : "windows-x64");
        string dest = Path.Combine(parent, Contract[..12] + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dest);
        foreach (string f in Directory.EnumerateFiles(from))
            if (!Diagnostics.IsLocalReport(f) && !f.EndsWith(".pdb") && !Path.GetFileName(f).StartsWith('.') && Path.GetFileName(f) is not ("Game.dll" or "game.toml" or "build.json" or "Play.cmd")) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)));
        foreach (string d in Directory.EnumerateDirectories(from))
            if (Path.GetFileName(d) is "ru" or "en" or "runtimes") Copy(d, Path.Combine(dest, Path.GetFileName(d)));
        File.Copy(Module, Path.Combine(dest, "Game.dll"));
        File.Copy(Path.Combine(Root, "game.toml"), Path.Combine(dest, "game.toml"));
        foreach (string d in ContentFolders)
            if (Directory.Exists(Path.Combine(Root, d))) Copy(Path.Combine(Root, d), Path.Combine(dest, d));
        Directory.CreateDirectory(Path.Combine(dest, "notices"));
        foreach (var (name, data) in notices)
            File.WriteAllBytes(Path.Combine(dest, "notices", name), data);
        string noticesSha256 = Wire.Digest(notices["components.json"]);
        if (development) File.WriteAllText(Path.Combine(dest, "Play.cmd"), "@echo off\r\n\"%~dp0forge.exe\" run --project \"%~dp0.\"\r\n");
        var files = Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories).Count() + 1;
        var report = new { project = Id, development, contract = Contract, exe, files, noticesSha256 };
        Wire.Atomic(Path.Combine(dest, "build.json"), JsonSerializer.SerializeToUtf8Bytes(report, Wire.Json));
        return new { project = Id, development, contract = Contract, exe = Path.Combine(dest, exe), files };
    }
#endif
}
