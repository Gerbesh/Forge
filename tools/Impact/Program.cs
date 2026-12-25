using System.Security.Cryptography;
using System.Text.Json;
using Forge.Impact;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented=true, AllowDuplicateProperties=false };
(string Version, SourceGraph Graph, string[] CompilerGaps)? cache=null;
try
{
    if (args is [var api,"impact","--project",var folder,"--mcp"])
    {
        var path=Path.GetFullPath(folder);
        if (!File.Exists(Path.Combine(path,"Game.csproj"))) throw new InvalidDataException("Expected a source project");
        return ImpactServer.Run((kind,value)=>Query(api,path,"--"+kind,value));
    }
    if (args is not [var sdk,"impact","--project",var project,var mode,var query] || mode is not ("--file" or "--entity"))
        throw new ArgumentException("forge.cmd impact --project <source> (--file <relative/path> | --entity <key> | --mcp)");
    Console.WriteLine(JsonSerializer.Serialize(Query(sdk,Path.GetFullPath(project),mode,query),json));
    return 0;
}
catch (Exception error) when (error is JsonException or IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
{
    Console.WriteLine(JsonSerializer.Serialize(new {error=error.Message,testSelection="runFullSuite"},json));
    return 2;
}

object Query(string sdk,string root,string mode,string query)
{
    if (string.IsNullOrWhiteSpace(query) || query.Length>512 || query.Any(char.IsControl) ||
        (mode=="--file" && (Path.IsPathRooted(query) || query.Contains(':') ||
            query.Replace('\\','/').Split('/').Any(piece=>piece is "." or ".." or ""))))
        throw new ArgumentException("Expected a relative project path or an entity key");
    var paths = Index(root);
    var sdkVersion = Digest(sdk);
    var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {paths,sdkVersion})));
    var graph = new SourceGraph(paths);
    if (cache is { } hit && hit.Version==version)
        graph=hit.Graph;
    else
    {
        graph.Build(sdk,root);
        cache=(version,graph,graph.Gaps.ToArray());
    }
    // Resolve() reports query-local gaps, so an invalid earlier key cannot taint later requests.
    graph.Gaps.Clear();
    graph.Gaps.UnionWith(cache.Value.CompilerGaps);
    var catalog = new SortedDictionary<string,Entry>(StringComparer.Ordinal);
    foreach (var name in paths.Keys.Where(n=>n.StartsWith("entities/") && n.EndsWith(".json")))
    {
        var item = JsonSerializer.Deserialize<Entity>(File.ReadAllBytes(Path.Combine(root,name)),json);
        if (item is not { Schema:1, Key:{Length:>0}, Related:not null, Links:not null } ||
            item.Links.Values.Any(a=>a==null || a.Any(string.IsNullOrEmpty)))
            throw new InvalidDataException("Invalid entity "+name);
        var links = item.Links.Where(x=>x.Key!="tests").SelectMany(x=>x.Value).SelectMany(graph.Resolve).ToList();
        links.Add(new Site(name));
        var tests = item.Links.GetValueOrDefault("tests",[]);
        foreach (var test in tests) _=graph.Resolve(test);
        if (tests.Length==0) graph.Gaps.Add("No tests declared by "+item.Key);
        catalog.Add(item.Key,new Entry(item,links,tests));
    }
    if (catalog.Count==0) throw new InvalidDataException("No project entities");
    if (mode=="--entity" && !catalog.ContainsKey(query)) throw new ArgumentException("Unknown entity "+query);
    if (mode=="--file")
    {
        query=query.Replace('\\','/');
        if (!paths.ContainsKey(query)) graph.Gaps.Add("Unindexed or removed file "+query);
    }

    var results = new List<object>();
    var candidates = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var (key,entry) in catalog)
    {
        foreach (var related in entry.Item.Related)
            if (!catalog.ContainsKey(related)) graph.Gaps.Add("Unknown relation "+key+" -> "+related);
        if (mode=="--entity" && key!=query) continue;
        var via = graph.Walk(entry.Links);
        var shared = new[] {"game.toml","Game.csproj","shaders/grade.wgsl","materials/lighting.json","ui/order.json"};
        foreach (var file in shared.Where(paths.ContainsKey)) via.TryAdd(new Site(file),null);
        var affected = via.Keys.Where(s=>mode=="--entity" || s.File==query).GroupBy(s=>s.File)
            .Select(g=>new {file=g.Key, witness=Trace(via,g.FirstOrDefault(graph.Methods.Contains) ?? g.First())})
            .OrderBy(x=>x.file,StringComparer.Ordinal).ToArray();
        if (affected.Length==0 && !entry.Tests.Any(t=>t.Split('#')[0]==query)) continue;
        candidates.UnionWith(entry.Tests);
        results.Add(new { key, entry.Item.Id, entry.Item.Related, entry.Tests, dependencies=affected });
    }
    if (results.Count==0) graph.Gaps.Add("No matching entity. Coverage is incomplete.");
    // Refuse to bind the output to a mixed version when the project changes during analysis.
    if (!paths.SequenceEqual(Index(root)) || Digest(sdk)!=sdkVersion)
        throw new IOException("Project changed during analysis. Retry with a stable working copy.");
    return new {
        version, sdkVersion, mode, query, files=paths.Count, members=graph.Edges.Count,
        edges=graph.Edges.Values.Sum(x=>x.Count), entities=results, tests=candidates,
        testSelection=graph.Gaps.Count!=0 || candidates.Count==0 ? "runFullSuite" : "declaredCandidates",
        gaps=graph.Gaps.Order(StringComparer.Ordinal),
        scope="Static C# members, catalog, common runtime files and constant GameContent.Resource paths. Dynamic behavior and custom builds require full testing."
    };
}
static List<Site> Trace(Dictionary<Site,Site?> via, Site last)
{
    var route = new List<Site>();
    for (Site? s=last; s!=null; s=via[s]) route.Add(s);
    route.Reverse();
    return route;
}

static string Digest(string path)
{
    using var stream=File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}

static SortedDictionary<string,string> Index(string root)
{
    var result=new SortedDictionary<string,string>(StringComparer.Ordinal);
    void Visit(string path)
    {
        var attrs=File.GetAttributes(path);
        if (attrs.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Unsupported reparse point "+path);
        if (attrs.HasFlag(FileAttributes.Directory))
            foreach (var item in Directory.EnumerateFileSystemEntries(path)) Visit(item);
        else result.Add(Path.GetRelativePath(root,path).Replace('\\','/'),Digest(path));
    }
    foreach (var file in new[]{"game.toml","Game.csproj"}) Visit(Path.Combine(root,file));
    foreach (var name in new[]{"code","entities","ui","localization","materials","assets","worlds","shaders","scenarios","mods","models"})
    {
        var folder=Path.Combine(root,name);
        if (Directory.Exists(folder)) Visit(folder);
    }
    return result;
}

record Entity(int Schema,string Key,uint Id,string[] Related,Dictionary<string,string[]> Links);
record Entry(Entity Item,List<Site> Links,string[] Tests);
