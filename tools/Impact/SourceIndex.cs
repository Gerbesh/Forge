using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace Forge.Impact;

// Only read local files. Project XML describes inputs, never build steps.
internal sealed class SourceIndex(string root)
{
    internal const string Manifest = "forge.impact.json";
    sealed record Layout(int Schema, string Catalog, string[] Projects, string[]? References);
    static readonly JsonSerializerOptions Formats = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal readonly SortedDictionary<string,string> Files = new(StringComparer.Ordinal);
    internal readonly SortedDictionary<string,Entity> Entities = new(StringComparer.Ordinal);
    internal readonly SortedSet<string> Sources = new(StringComparer.Ordinal);
    internal readonly SortedSet<string> References = new(StringComparer.Ordinal);
    internal readonly SortedSet<string> Shared = new(StringComparer.Ordinal);
    internal readonly Dictionary<string,List<string>> Embedded = new(StringComparer.Ordinal);
    internal readonly SortedSet<string> Gaps = new(StringComparer.Ordinal);
    readonly HashSet<string> projects = new(StringComparer.Ordinal);
    internal bool External => Files.ContainsKey(Manifest);
    internal ResourceGraph Resources { get; private set; } = null!;

    SourceIndex WithResources()
    {
        Resources=new ResourceGraph(root,external:External);
        var roots=External
            ? Entities.Values.SelectMany(e=>e.Links.Values).SelectMany(x=>x).Select(x=>x.Split('#',2)[0])
            : Files.Keys.Where(p=>ResourceGraph.RuntimeAreas.Contains(p.Split('/')[0]) && !Entities.ContainsKey(p));
        Resources.Scan(roots.Where(p=>Files.ContainsKey(p) && p.Contains('/')));
        foreach (var (name,digest) in Resources.Files) Files[name]=digest;
        return this;
    }

    internal static string Digest(string path)
    {
        using var stream=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    string Local(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains(':') || name.Contains('\\') ||
            name.Split('/').Any(s=>s is "" or "." or ".." || s.EndsWith('.') || s.EndsWith(' ') ||
                s.IndexOfAny(Path.GetInvalidFileNameChars())>=0))
            throw new InvalidDataException("Expected a project-local path: "+name);
        var path=root;
        foreach (var part in name.Split('/'))
        {
            path=Path.Combine(path,part);
            if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Unsupported reparse point "+name);
        }
        return path;
    }

    string Relative(string path) => Path.GetRelativePath(root,path).Replace('\\','/');

    void Add(string name)
    {
        if (!Files.ContainsKey(name)) Files.Add(name,Digest(Local(name)));
    }

    byte[] Read(string name)
    {
        var bytes=File.ReadAllBytes(Local(name));
        Files[name]=Convert.ToHexString(SHA256.HashData(bytes));
        return bytes;
    }

    void Catalog(string name)
    {
        var item=JsonSerializer.Deserialize<Entity>(Read(name),Formats);
        if (item is not { Schema:1, Key:{Length:>0}, Related:not null, Links:not null } ||
            item.Links.Values.Any(a=>a==null || a.Any(string.IsNullOrEmpty)) ||
            item.Related.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Invalid entity "+name);
        Entities.Add(name,item);
    }

    void Walk(string name, bool sourceOnly=false)
    {
        var path=name.Length==0?root:Local(name);
        if (Directory.Exists(path))
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                var part=Path.GetFileName(child);
                if (sourceOnly && (part is "bin" or "obj" || part.StartsWith('.'))) continue;
                Walk(Relative(child),sourceOnly);
            }
            return;
        }
        if (!External && name.StartsWith("entities/",StringComparison.Ordinal) && name.EndsWith(".json",StringComparison.Ordinal))
            Catalog(name);
        else if (name.EndsWith(".cs",StringComparison.Ordinal) && (sourceOnly || name.StartsWith("code/",StringComparison.Ordinal)))
        {
            Add(name);
            Sources.Add(name);
        }
        else if (!sourceOnly) Add(name);
    }

    void Project(string name)
    {
        if (!projects.Add(name)) return;
        if (!name.EndsWith(".csproj",StringComparison.Ordinal)) throw new InvalidDataException("Expected .csproj: "+name);
        var folder=Path.GetDirectoryName(Local(name))!;
        var doc=ReadProject(name);
        Shared.Add(name);
        Walk(Relative(folder)=="."?"":Relative(folder),sourceOnly:true);
        // Static analysis deliberately excludes generated inputs and MSBuild execution.
        foreach (var item in doc.Descendants())
        {
            var tag=item.Name.LocalName;
            if (tag is "Compile" or "Import" or "Target" or "EnableDefaultCompileItems")
                Gaps.Add($"Custom build rules in {name}: {tag}");
            if (tag is not ("ProjectReference" or "EmbeddedResource")) continue;
            var include=item.Attribute("Include")?.Value.Replace('\\','/');
            if (string.IsNullOrEmpty(include) || include.IndexOfAny(['$', ';', ':', '?','@','%'])>=0 ||
                Path.IsPathRooted(include) || Path.GetDirectoryName(include)!.Contains('*') ||
                item.AncestorsAndSelf().Any(x=>x.Attribute("Condition")!=null))
            {
                Gaps.Add($"Unsupported {tag} in {name}: {include}");
                continue;
            }
            var rel=Relative(Path.GetFullPath(include,folder));
            if (tag=="ProjectReference")
            {
                Project(rel);
                continue;
            }
            string? logical=item.Attribute("LogicalName")?.Value ?? item.Element("LogicalName")?.Value;
            if (string.IsNullOrEmpty(logical))
            {
                Gaps.Add($"Missing LogicalName in {name}: {include}");
                continue;
            }
            var matches=new List<string>();
            if (rel.Contains('*'))
            {
                var parent=Path.GetDirectoryName(rel)!.Replace('\\','/');
                var directory=parent.Length==0?root:Local(parent);
                if (Directory.Exists(directory))
                    matches.AddRange(Directory.EnumerateFiles(directory,Path.GetFileName(rel)).Select(Relative).Order(StringComparer.Ordinal));
            }
            else
            {
                if (!File.Exists(Local(rel))) Gaps.Add($"Missing embedded resource {rel} in {name}");
                // Preserve reverse lookup of a deleted file from its literal include.
                matches.Add(rel);
            }
            if (matches.Count==0) Gaps.Add($"Missing embedded resource {rel} in {name}");
            foreach (var file in matches)
            {
                if (File.Exists(Local(file))) Add(file);
                var key=logical.Replace("%(Filename)",Path.GetFileNameWithoutExtension(file))
                               .Replace("%(Extension)",Path.GetExtension(file));
                if (!Embedded.TryGetValue(key,out var mapped)) Embedded[key]=mapped=[];
                if (!mapped.Contains(file)) mapped.Add(file);
                if (mapped.Count>1) Gaps.Add("Ambiguous embedded resource "+key);
            }
        }
    }

    XDocument ReadProject(string name)
    {
        try
        {
            using var reader=XmlReader.Create(new MemoryStream(Read(name)),new XmlReaderSettings { DtdProcessing=DtdProcessing.Prohibit });
            return XDocument.Load(reader);
        }
        catch (XmlException ex) { throw new InvalidDataException($"Invalid {name}: {ex.Message}"); }
    }

    internal static SourceIndex Open(string root)
    {
        var index=new SourceIndex(root);
        if (!File.Exists(index.Local(Manifest)))
        {
            foreach (var file in new[]{"game.toml","Game.csproj"}) index.Add(file);
            foreach (var name in new[]{"code","entities","ui","localization","materials","assets","worlds","shaders","scenarios","mods","models","animations","saves","tests"})
                if (Directory.Exists(index.Local(name))) index.Walk(name);
            index.Shared.UnionWith(new[]{"game.toml","Game.csproj","shaders/grade.wgsl","materials/lighting.json","ui/order.json"}.Where(index.Files.ContainsKey));
            return index.WithResources();
        }

        var spec=JsonSerializer.Deserialize<Layout>(index.Read(Manifest),Formats);
        if (spec is not {Schema:1, Catalog:{Length:>0}, Projects:{Length:>0}} ||
            spec.Projects.Concat(spec.References??[]).Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Invalid "+Manifest);
        index.Shared.Add(Manifest);
        foreach (var path in spec.Projects) index.Project(path);
        foreach (var reference in spec.References??[])
        {
            if (!reference.EndsWith(".dll",StringComparison.Ordinal)) throw new InvalidDataException("Expected metadata DLL: "+reference);
            index.Add(reference);
            index.References.Add(reference);
            index.Shared.Add(reference);
        }
        foreach (var path in Directory.EnumerateFiles(index.Local(spec.Catalog),"*.json").Order(StringComparer.Ordinal))
            index.Catalog(index.Relative(path));
        foreach (var item in index.Entities.Values)
            foreach (var reference in item.Links.Values.SelectMany(x=>x))
            {
                var file=reference.Split('#',2)[0];
                if (!index.Files.ContainsKey(file) && File.Exists(index.Local(file))) index.Add(file);
            }
        return index.WithResources();
    }
}
