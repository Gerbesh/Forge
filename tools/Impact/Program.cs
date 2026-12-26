using System.Security.Cryptography;
using System.Text.Json;
using Forge.Impact;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented=true, AllowDuplicateProperties=false };
(string Binding, SourceGraph Graph, string[] CompilerGaps)? cache=null;
try
{
    if (args is [var api,"impact","--project",var folder,"--mcp"])
    {
        var path=Path.GetFullPath(folder);
        if (!File.Exists(Path.Combine(path,"Game.csproj")) && !File.Exists(Path.Combine(path,SourceIndex.Manifest)))
            throw new InvalidDataException("Expected a source project");
        return ImpactServer.Run((kind,value)=>Query(api,path,"--"+kind,value));
    }
    if (args is [var host,"impact","--project",var directory,"--stamp"])
    {
        var index=SourceIndex.Open(Path.GetFullPath(directory));
        var sdkVersion=SourceIndex.Digest(host);
        Console.WriteLine(JsonSerializer.Serialize(new {version=Version(index.Files,sdkVersion),sdkVersion,
            files=index.Files.Count,sources=index.Sources.Count},json));
        return 0;
    }
    if (args is [var lib,"context",var id,"--project",var source,"--source"])
        args=[lib,"impact","--project",source,"--context",id];
    if (args is not [var sdk,"impact","--project",var project,var mode,var query] || mode is not ("--file" or "--entity" or "--context"))
        throw new ArgumentException("forge.cmd impact --project <source> (--file <relative/path> | --entity <key> | --context <key> | --stamp | --mcp)");
    Console.WriteLine(JsonSerializer.Serialize(Query(sdk,Path.GetFullPath(project),mode,query),json));
    return 0;
}
catch (Exception error) when (error is JsonException or IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
{
    Console.WriteLine(JsonSerializer.Serialize(new {error=error.Message,testSelection="runFullSuite"},json));
    return 2;
}

static string Version(SortedDictionary<string,string> paths,string sdkVersion) =>
    Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {paths,sdkVersion})));

object Query(string sdk,string root,string mode,string query)
{
    if (string.IsNullOrWhiteSpace(query) || query.Length>512 || query.Any(char.IsControl) ||
        (mode=="--file" && (Path.IsPathRooted(query) || query.Contains(':') ||
            query.Replace('\\','/').Split('/').Any(piece=>piece is "." or ".." or ""))))
        throw new ArgumentException("Expected a relative project path or an entity key");
    var index=SourceIndex.Open(root);
    var paths=index.Files;
    var sdkVersion = SourceIndex.Digest(sdk);
    var version = Version(paths,sdkVersion);
    // Data edits change the public version. Only a different file set, build
    // description, metadata or C# content requires another Roslyn compilation.
    var inputs = paths.Select(p=>new {file=p.Key,hash=index.Sources.Contains(p.Key) || index.Shared.Contains(p.Key) ? p.Value : null});
    var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {inputs,sdkVersion})));
    SourceGraph graph;
    if (cache is { } hit && hit.Binding==binding)
        graph=hit.Graph;
    else
    {
        graph=new SourceGraph(index);
        graph.Build(sdk,root);
        cache=(binding,graph,graph.Gaps.ToArray());
    }
    // Resolve() reports query-local gaps, so an invalid earlier key cannot taint later requests.
    graph.Gaps.Clear();
    graph.Gaps.UnionWith(cache.Value.CompilerGaps);
    graph.Gaps.UnionWith(index.Resources.Errors);
    var catalog = new SortedDictionary<string,Entry>(StringComparer.Ordinal);
    foreach (var (name,item) in index.Entities)
    {
        var links = item.Links.Where(x=>x.Key!="tests").SelectMany(x=>x.Value).SelectMany(graph.Resolve).ToList();
        links.Add(new Site(name));
        var tests = item.Links.GetValueOrDefault("tests",[]);
        foreach (var test in tests) _=graph.Resolve(test);
        if (tests.Length==0) graph.Gaps.Add("No tests declared by "+item.Key);
        if (!catalog.TryAdd(item.Key,new Entry(item,links,tests,name)))
            throw new InvalidDataException($"Duplicate entity {item.Key} in {name}");
    }
    if (catalog.Count==0) throw new InvalidDataException("No project entities");
    if (mode!="--file" && !catalog.ContainsKey(query)) throw new ArgumentException("Unknown entity "+query);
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
        if (mode!="--file" && key!=query) continue;
        var via = graph.Walk(entry.Links.Concat(index.Shared.Select(file=>new Site(file))), index.Resources);
        if (mode=="--context")
        {
            var dependencies=via.Keys.Select(x=>x.File).Distinct().Order(StringComparer.Ordinal).ToArray();
            var assets=dependencies.Where(f=>!index.Sources.Contains(f) && !index.Shared.Contains(f) && f!=entry.Definition).ToArray();
            var traces=assets.Take(24).Where(f=>via.GetValueOrDefault(new Site(f))!=null)
                .ToDictionary(f=>f,f=>Trace(via,new Site(f)),StringComparer.Ordinal);
            var locations=entry.Links.Where(s=>s.Symbol!=null).GroupBy(s=>s.File+"#"+s.Symbol)
                .ToDictionary(g=>g.Key,g=>g.Select(s=>s.Line).Distinct().Order().ToArray(),StringComparer.Ordinal);
            candidates.UnionWith(entry.Tests);
            results.Add(new {key,entry.Item.Id,entry.Definition,entry.Item.Related,entry.Item.Links,locations,traces,
                dependencyCount=dependencies.Length, resourceCount=assets.Length,resources=assets.Take(24)});
            continue;
        }
        var affected = via.Keys.Where(s=>mode=="--entity" || s.File==query).GroupBy(s=>s.File)
            .Select(g=>new {file=g.Key, witness=Trace(via,g.FirstOrDefault(graph.Methods.Contains) ?? g.First())})
            .OrderBy(x=>x.file,StringComparer.Ordinal).ToArray();
        if (affected.Length==0 && !entry.Tests.Any(t=>t.Split('#')[0]==query)) continue;
        candidates.UnionWith(entry.Tests);
        results.Add(new { key, entry.Item.Id, entry.Item.Related, entry.Tests, dependencies=affected });
    }
    if (results.Count==0) graph.Gaps.Add("No matching entity. Coverage is incomplete.");
    // Refuse to bind the output to a mixed version when the project changes during analysis.
    if (!paths.SequenceEqual(SourceIndex.Open(root).Files) || SourceIndex.Digest(sdk)!=sdkVersion)
        throw new IOException("Project changed during analysis. Retry with a stable working copy.");
    // Never let an alphabetical list of dynamic calls hide broken files in the compact view.
    var diagnostics=graph.Gaps.OrderBy(g=>g.StartsWith("Dynamic ",StringComparison.Ordinal) ||
        g.StartsWith("Virtual ",StringComparison.Ordinal) || g.StartsWith("Indirect ",StringComparison.Ordinal))
        .ThenBy(g=>g,StringComparer.Ordinal).ToArray();
    return new {
        version, binding, sdkVersion, mode, query, files=paths.Count, sources=index.Sources.Count, members=graph.Edges.Count,
        edges=graph.Edges.Values.Sum(x=>x.Count)+index.Resources.EdgeCount,
        resourceEdges=index.Resources.EdgeCount, entities=results, tests=candidates,
        testSelection=graph.Gaps.Count!=0 || candidates.Count==0 ? "runFullSuite" : "declaredCandidates",
        gapCount=diagnostics.Length,gaps=mode=="--context"?diagnostics.Take(8):diagnostics,
        scope=index.External ?
            "Source adapter: combined C# sources, explicit links and embedded resources. Build tasks and runtime dispatch are not executed." :
            "Static C# members, catalog, common files, constant GameContent paths, JSON links and mesh manifests. Dynamic behavior and custom builds require full testing."
    };
}
static List<Site> Trace(Dictionary<Site,Site?> via, Site last)
{
    var route = new List<Site>();
    for (Site? s=last; s!=null; s=via[s]) route.Add(s);
    route.Reverse();
    return route;
}

record Entity(int Schema,string Key,uint? Id,string[] Related,Dictionary<string,string[]> Links);
record Entry(Entity Item,List<Site> Links,string[] Tests,string Definition);
