using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge;

/// <summary>A typed, project-relative edge serialized as {"$resource":"area/file"}.</summary>
public sealed record ResourceReference([property: JsonPropertyName("$resource")] string Path);

public sealed record ResourceEdge(string From, string Pointer, string Kind, string Target, string Status);

/// <summary>Dependencies of structured game data and packed meshes. No game code or importers run here.</summary>
public sealed class ResourceGraph
{
    // Keep in the same order as package hashing. Authoring inputs are not installed.
    public static IReadOnlyList<string> RuntimeAreas { get; } = Array.AsReadOnly(new[]
    {
        "entities", "worlds", "materials", "assets", "shaders", "localization", "ui", "scenarios", "mods", "animations"
    });

    readonly string root;
    readonly bool packaged;
    readonly bool external;
    readonly HashSet<string> visited = new(StringComparer.Ordinal);
    readonly Queue<string> pending = new();
    readonly Dictionary<string,List<ResourceEdge>> outgoing = new(StringComparer.Ordinal);
    readonly SortedDictionary<string,string> files = new(StringComparer.Ordinal);
    readonly SortedSet<string> errors = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string,string> Files => files;
    public IReadOnlyCollection<string> Errors => errors;
    public int EdgeCount => outgoing.Values.Sum(x=>x.Count);

    public ResourceGraph(string root, bool packaged=false, bool external=false)
    {
        this.root = Path.GetFullPath(root);
        this.packaged = packaged;
        this.external = external;
    }

    internal static string Local(string root,string relative,bool installed)
    {
        if (string.IsNullOrEmpty(relative) || relative.Contains('\\') || relative.Contains(':') ||
            relative.Contains('#') || relative.Any(char.IsControl))
            throw new InvalidDataException($"Invalid project resource path '{relative}'");
        string[] parts=relative.Split('/');
        if (parts.Length<2 || parts.Any(x=>x is "" or "." or ".." || x.EndsWith(' ') || x.EndsWith('.') ||
                x.IndexOfAny(Path.GetInvalidFileNameChars())>=0))
            throw new InvalidDataException($"Invalid project resource path '{relative}'");
        if (installed && !RuntimeAreas.Contains(parts[0]))
            throw new InvalidDataException($"Not an installed resource path '{relative}'");
        var path=root;
        foreach (var part in parts)
        {
            path=Path.Combine(path,part);
            if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Resource crosses a link: {relative}");
        }
        return path;
    }

    public IEnumerable<ResourceEdge> Direct(string name) =>
        outgoing.TryGetValue(name,out var links) ? links : [];

    public IEnumerable<ResourceEdge> Reachable(IEnumerable<string> roots)
    {
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var todo=new Queue<string>(roots);
        while (todo.TryDequeue(out var name))
        {
            if (!seen.Add(name)) continue;
            foreach (var link in Direct(name))
            {
                yield return link;
                todo.Enqueue(link.Target);
            }
        }
    }

    static JsonDocument Parse(byte[] bytes)
    {
        var memory=bytes.AsMemory();
        if (memory.Span.StartsWith(Encoding.UTF8.Preamble)) memory=memory[Encoding.UTF8.Preamble.Length..];
        return JsonDocument.Parse(memory,new JsonDocumentOptions {AllowDuplicateProperties=false});
    }

    public void Scan(IEnumerable<string> roots)
    {
        foreach (var entry in roots)
            if (entry.EndsWith(".json",StringComparison.OrdinalIgnoreCase)) pending.Enqueue(entry);
        while (pending.TryDequeue(out var name))
        {
            if (!visited.Add(name)) continue;
            var path=Local(root,name,false);
            if (!File.Exists(path)) continue; // Missing edges are reported by the referring document.
            try
            {
                var bytes=File.ReadAllBytes(path);
                files[name]=Convert.ToHexString(SHA256.HashData(bytes));
                using var doc=Parse(bytes);
                var value=doc.RootElement;
                if (name.EndsWith("/manifest.json",StringComparison.Ordinal) &&
                    value.ValueKind==JsonValueKind.Object && value.TryGetProperty("geometry_sha256",out _))
                    Mesh(name,value);
                else ScanValue(name,value,"");
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
            {
                errors.Add($"{name}: {ex.Message}");
            }
        }
    }

    void ScanValue(string file,JsonElement value,string pointer)
    {
        if (value.ValueKind==JsonValueKind.Array)
        {
            int i=0;
            foreach (var item in value.EnumerateArray()) ScanValue(file,item,pointer+"/"+i++);
        }
        if (value.ValueKind!=JsonValueKind.Object) return;
        foreach (var field in value.EnumerateObject())
        {
            var at=pointer+"/"+field.Name.Replace("~","~0").Replace("/","~1");
            if (field.Name!="$resource") ScanValue(file,field.Value,at);
            else if (field.Value.ValueKind!=JsonValueKind.String || value.GetPropertyCount()!=1)
                errors.Add($"{file}{at}: expected a single $resource string");
            else Connect(file,at,"resource",field.Value.GetString()!);
        }
    }

    void Mesh(string file,JsonElement value)
    {
        if (value.GetProperty("version").GetInt32()!=2 || value.GetProperty("validation").GetString()!="ok")
            throw new InvalidDataException("Expected a validated v2 mesh");
        string source=value.GetProperty("source").GetString() ?? throw new InvalidDataException("Missing model path");
        if (!source.EndsWith(".glb",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Expected a GLB source");
        Connect(file,"/geometry_sha256","geometry",file[..^"manifest.json".Length]+"geometry.bin",
            value.GetProperty("geometry_sha256").GetString());
        Connect(file,"/source","modelSource",source,value.GetProperty("source_sha256").GetString());
        var options=value.GetProperty("sidecar");
        if (!String.Equals(value.GetProperty("sidecar_sha256").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(options.GetRawText()+"\n"))),StringComparison.OrdinalIgnoreCase))
            errors.Add($"{file}/sidecar: packed placement checksum mismatch");
        var sidecar=source+".forge.json";
        if (options.GetPropertyCount()!=0 || (!packaged && File.Exists(Local(root,sidecar,false))))
            Connect(file,"/sidecar","placement",sidecar,options:options);
    }

    void Connect(string from,string at,string kind,string target,string? expected=null,JsonElement? options=null)
    {
        bool authoring=kind is "modelSource" or "placement";
        string status="located";
        string file;
        try { file=Local(root,target,!external && !authoring); }
        catch (InvalidDataException ex)
        {
            errors.Add($"{from}{at}: {ex.Message}");
            return;
        }
        if (authoring && packaged) status="notPackaged";
        else if (!File.Exists(file)) status="missing";
        else
        {
            if (options is { } sidecar)
            {
                var bytes=File.ReadAllBytes(file);
                files[target]=Convert.ToHexString(SHA256.HashData(bytes));
                try
                {
                    using var doc=Parse(bytes);
                    if (!JsonElement.DeepEquals(sidecar,doc.RootElement)) status="stale";
                }
                catch (JsonException) { status="invalid"; }
            }
            else
            {
                if (!files.ContainsKey(target))
                {
                    using var stream=File.OpenRead(file);
                    files[target]=Convert.ToHexString(SHA256.HashData(stream));
                }
                if (kind is "geometry" or "modelSource" && !String.Equals(files[target],expected,StringComparison.OrdinalIgnoreCase))
                    status="stale";
                if (target.EndsWith(".json",StringComparison.OrdinalIgnoreCase)) pending.Enqueue(target);
            }
        }
        if (status is not ("located" or "notPackaged"))
            errors.Add($"{from}{at} -> {target}: {status} {kind}"+(status=="stale"?" (repack the model)":""));
        if (!outgoing.TryGetValue(from,out var edges)) outgoing[from]=edges=[];
        edges.Add(new(from,at,kind,target,status));
    }
}
