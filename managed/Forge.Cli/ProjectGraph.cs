using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Forge;

/// <summary>Declared edges plus source locations. No assembly loading or execution during validation.</summary>
internal static class ProjectGraph
{
    sealed record Entity(int Schema, uint Id, string Key, string[] Related, Dictionary<string, string[]> Links);
    sealed record Link(string Kind, string Path, string? Symbol, int? Line, string Status);
    sealed record Node(string Source, Entity Definition, List<Link> Links);
    static readonly JsonSerializerOptions Formats = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    static readonly Regex Key = new(@"^[a-zA-Z_][a-zA-Z0-9_-]*(?:\.[a-zA-Z_][a-zA-Z0-9_-]*)*\z", RegexOptions.NonBacktracking);
    // This is a declaration locator, not a C# call graph. Overloads remain ambiguous.
    static readonly Regex Declaration = new(
        @"^\s*(?:(?:public|private|internal|protected|static|sealed|partial|async|virtual|override|readonly)\s+)+" +
        @"[\w.<>,\[\]?]+\s+(?<symbol>\w+)\s*(?:\(|=>|\{)", RegexOptions.NonBacktracking);

    internal sealed record Location(string Kind, string Path, string Symbol, int Line, string Status);
    internal sealed record CodePage(Location Location, string Digest, string[] Lines);
    internal sealed record SourceBook(uint Id, string Key, string Workspace, string Version,
        string Contract, string Branch, long Tick, string? Active, CodePage[] Pages)
    {
        public object Excerpt(int number)
        {
            if (number<1 || number>Pages.Length)
                throw new ArgumentOutOfRangeException(nameof(number), $"Expected a declaration from 1 to {Pages.Length}");
            var page = Pages[number-1];
            int start = Math.Max(0,page.Location.Line-5);
            return new
            {
                Id, Key, Workspace, Version, Contract, Branch, Tick, Active, number,
                page.Location, page.Digest, declarations = Pages.Select(p=>p.Location),
                firstLine = start+1,
                lines = page.Lines.Skip(start).Take(17).Select(line=>line.Length<=512 ? line : line[..512]+"…")
            };
        }
    }

    sealed class Index(string root, bool pinCode)
    {
        public readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal);
        public readonly List<string> Errors = [];
        public readonly List<string> Warnings = [];
        public ResourceGraph Resources { get; private set; } = null!;
        public readonly bool Packaged = File.Exists(Path.Combine(root, "Game.dll")) &&
            !File.Exists(Path.Combine(root, "Game.csproj")) && !Directory.Exists(Path.Combine(root, "code"));
        readonly Dictionary<string, Dictionary<string, List<int>>> symbols = new(StringComparer.Ordinal);
        readonly SortedDictionary<string, string> files = new(StringComparer.Ordinal);
        public readonly Dictionary<string,(string Digest,string[] Lines)> Documents = new(StringComparer.Ordinal);
        int remaining = 8*1024*1024;
        string? sampleRoot;
        public string Version => Wire.Digest(JsonSerializer.SerializeToUtf8Bytes(files));
        public string Status => Errors.Count != 0 ? "invalid" : Warnings.Count != 0 ? "partial" : "declared";

        // Rebuild on every small-project query, reading and hashing each referenced file once.
        // This also catches edits made within one filesystem timestamp interval.
        Dictionary<string, List<int>> ReadFile(string path, string full)
        {
            if (symbols.TryGetValue(path, out var cached)) return cached;
            Dictionary<string, List<int>> table = new(StringComparer.Ordinal);
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = File.ReadAllBytes(full);
                files[path] = Wire.Digest(bytes);
                // Keep the text used to locate each declaration, never reopen a
                // path reported by a running game. Bound the retained snapshot.
                bool keep = pinCode && path.StartsWith("code/", StringComparison.Ordinal)
                    && bytes.Length<=remaining && bytes.Length<=2*1024*1024;
                List<string>? lines = keep ? [] : null;
                using var source = new StringReader(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
                int number = 0;
                while (source.ReadLine() is { } line)
                {
                    number++;
                    lines?.Add(line);
                    var match = Declaration.Match(line);
                    if (!match.Success) continue;
                    string symbol = match.Groups["symbol"].Value;
                    if (!table.TryGetValue(symbol, out var positions)) table[symbol] = positions = [];
                    positions.Add(number);
                }
                if (lines != null)
                {
                    remaining -= bytes.Length;
                    Documents[path]=(files[path],lines.ToArray());
                }
            }
            else
            {
                using var stream = File.OpenRead(Path.Combine(root, path));
                files[path] = Convert.ToHexString(SHA256.HashData(stream));
            }
            return symbols[path] = table;
        }

        string Resolve(string source, string reference, string path, string? symbol, out int? line)
        {
            line = null;
            string diagnostic = $"{source}: {reference}";
            var segments = path.Split('/');
            if (segments.Length < 2 || segments.Any(s => s is "" or "." or ".." ||
                    s.EndsWith('.') || s.EndsWith(' ') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                (symbol != null && (!Key.IsMatch(symbol) || !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException($"{diagnostic}: invalid project-local path or symbol");
            bool archived = Packaged && path.StartsWith("code/", StringComparison.Ordinal);
            if (archived)
            {
                if (!path.EndsWith(".cs",StringComparison.OrdinalIgnoreCase)) return "notPackaged";
                sampleRoot ??= Wire.Digest(File.ReadAllBytes(Path.Combine(root,"Game.dll")));
                segments = ["authoring", "sources", sampleRoot, .. segments];
            }
            string full = root;
            foreach (string part in segments)
            {
                full = Path.Combine(full, part);
                if (Path.Exists(full) && File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"{diagnostic}: link leaves the regular project tree");
            }
            if (!File.Exists(full))
            {
                if (archived) return "notPackaged";
                Errors.Add($"{diagnostic}: file not found");
                return "missingFile";
            }
            var table = ReadFile(path, full);
            string status = archived ? "archived" : "located";
            if (symbol == null) return status;
            if (!table.TryGetValue(symbol, out var positions))
            {
                Errors.Add($"{diagnostic}: declaration not found");
                return "missingSymbol";
            }
            if (positions.Count > 1)
            {
                Warnings.Add($"{diagnostic}: ambiguous declaration on lines {string.Join(", ", positions)}");
                return "ambiguous";
            }
            line = positions[0];
            return status;
        }

        public void Build()
        {
            var dir = Path.Combine(root, "entities");
            if (!Directory.Exists(dir)) throw new InvalidDataException("entities/: entity catalog not found");
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("entities/: expected a regular directory");
            Dictionary<uint, string> ids = [];
            foreach (var path in Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.Ordinal))
            {
                string source = "entities/" + Path.GetFileName(path);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"{source}: expected a regular file");
                var bytes = File.ReadAllBytes(path);
                files[source] = Wire.Digest(bytes);
                Entity? e;
                try { e = JsonSerializer.Deserialize<Entity>(bytes, Formats); }
                catch (JsonException ex) { throw new InvalidDataException($"{source}: {ex.Message}", ex); }
                if (e is null || e.Schema != 1 || e.Id == 0 || e.Key == null || !Key.IsMatch(e.Key) || e.Links == null || e.Related == null)
                    throw new InvalidDataException($"{source}: require schema 1, nonzero id, key, links and related");
                if (!ids.TryAdd(e.Id, source))
                    throw new InvalidDataException($"{source}: duplicate id {e.Id} also in {ids[e.Id]}");
                var node = new Node(source, e, []);
                if (!Nodes.TryAdd(e.Key, node))
                    throw new InvalidDataException($"{source}: duplicate key {e.Key} also in {Nodes[e.Key].Source}");
                foreach (var (kind, refs) in e.Links)
                {
                    if (!Key.IsMatch(kind) || refs == null || refs.Length == 0)
                        throw new InvalidDataException($"{source}: invalid or empty link group '{kind}'");
                    foreach (string reference in refs)
                    {
                        if (string.IsNullOrWhiteSpace(reference)) throw new InvalidDataException($"{source}: empty {kind} link");
                        string[] parts = reference.Split('#', 2);
                        string? symbol = parts.ElementAtOrDefault(1);
                        string status = Resolve(source, reference, parts[0], symbol, out int? line);
                        node.Links.Add(new(kind, parts[0], symbol, line, status));
                    }
                }
                if (!e.Links.ContainsKey("systems") || !e.Links.ContainsKey("tests"))
                    Warnings.Add($"{source}: incomplete coverage, no systems or tests declared");
            }
            if (Nodes.Count == 0) throw new InvalidDataException("entities/: no entity definitions");
            foreach (var n in Nodes.Values)
                foreach (var target in n.Definition.Related)
                    if (target == null || !Nodes.ContainsKey(target))
                        Errors.Add($"{n.Source}: related entity '{target}' not found");
            Resources=new ResourceGraph(root,packaged:Packaged);
            Resources.Scan(Nodes.Values.SelectMany(n=>n.Links).Where(l=>l.Status=="located").Select(l=>l.Path));
            foreach (var (path,hash) in Resources.Files) files[path]=hash;
            Errors.AddRange(Resources.Errors);
            if (Packaged) Warnings.Add("Game.dll build without code/. Archived sample text is read-only and may be incomplete.");
        }
    }

    public static object Validate(string root) => new Binding(root).Validate();

    // Pin the catalog and its resolved edges to a running instance. An editor may
    // change or even break the source files before the next successful reload.
    internal sealed class Binding
    {
        readonly Index index;
        readonly string root;
        readonly string? failure;

        public Binding(string root, bool pinCode = false)
        {
            this.root = root;
            index = new Index(root, pinCode);
            try { index.Build(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failure = ex.Message;
            }
        }

        public object Validate()
        {
            if (failure != null) throw new InvalidDataException(failure);
            if (index.Errors.Count != 0) throw new InvalidDataException(string.Join(Environment.NewLine, index.Errors));
            return new
            {
                status = index.Status,
                index.Version,
                entities = index.Nodes.Count,
                links = index.Nodes.Values.Sum(n => n.Links.Count),
                resourceEdges = index.Resources.EdgeCount,
                index.Warnings
            };
        }

        string Workspace(bool check)
        {
            if (failure != null) throw new InvalidDataException(failure);
            if (!check) return "current";
            var current = new Binding(root);
            if (current.failure != null) return "unavailable";
            return index.Version != current.index.Version || !index.Errors.SequenceEqual(current.index.Errors)
                ? "modified" : "current";
        }

        public object Context(IGame game, string branch, string key, string contract, bool checkWorkspace)
            => Describe(index, game, branch, key, contract, Workspace(checkWorkspace));

        public SourceBook Code(IGame game, string branch, string key, string contract, bool checkWorkspace)
        {
            var workspace = Workspace(checkWorkspace);
            var n = Find(index,key);
            var e = n.Definition;
            var instance = JsonSerializer.SerializeToElement(game.Inspect(e.Id),Wire.Json);
            string? hint = instance.ValueKind == JsonValueKind.Object && instance.TryGetProperty("source",out var source)
                && source.ValueKind == JsonValueKind.String ? source.GetString() : null;
            // A hint only orders declared, uniquely resolved links for this entity.
            var pages = n.Links.Where(l=>l.Line!=null && l.Symbol!=null && index.Documents.ContainsKey(l.Path))
                .DistinctBy(l=>(l.Path,l.Line)).OrderByDescending(l=>l.Path+"#"+l.Symbol==hint)
                .Select(l=>{
                    var document = index.Documents[l.Path];
                    return new CodePage(new(l.Kind,l.Path,l.Symbol!,l.Line!.Value,l.Status),document.Digest,document.Lines);
                }).ToArray();
            if (pages.Length==0) throw new InvalidOperationException($"No pinned C# declarations for {e.Key}");
            var first = pages[0].Location;
            return new(e.Id,e.Key,workspace,index.Version,contract,branch,game.Tick,
                first.Path+"#"+first.Symbol==hint ? hint : null,pages);
        }
    }

    static Node Find(Index index,string key) =>
        (uint.TryParse(key,out uint id) ? index.Nodes.Values.FirstOrDefault(e=>e.Definition.Id==id)
            : index.Nodes.GetValueOrDefault(key)) ?? throw new ArgumentException($"Entity '{key}' not found in entities/");

    static object Describe(Index index, IGame game, string branch, string key, string contract, string workspace)
    {
        var n = Find(index,key);
        var e = n.Definition;
        var tests = n.Links.Where(link => link.Kind == "tests" && link.Status == "located").ToArray();
        return new
        {
            n.Source,
            entity = new { e.Id, e.Key, e.Schema },
            instance = game.Inspect(e.Id),
            branch,
            tick = game.Tick,
            n.Links,
            resources = index.Resources.Reachable(n.Links.Select(l=>l.Path)),
            related = e.Related.Select(k => new { key = k, id = k == null ? null : index.Nodes.GetValueOrDefault(k)?.Definition.Id }),
            referencedBy = index.Nodes.Values.Where(other => other.Definition.Related.Contains(e.Key)).Select(other => other.Definition.Key),
            tests,
            testSelection = workspace == "current" && index.Status == "declared" && tests.Length != 0 ? "declaredCandidates" : "runFullSuite",
            coverage = new
            {
                status = index.Status,
                contract,
                workspace,
                index.Version,
                index.Packaged,
                index.Errors,
                index.Warnings,
                scope = "Catalog, JSON references, packed mesh inputs and lexical declaration locations. Dynamic references are not inferred."
            }
        };
    }
}
