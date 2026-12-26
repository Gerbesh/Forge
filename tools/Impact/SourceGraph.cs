using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Forge.Impact;

// Keep overloads distinct even on a single line. Names alone are only used for catalog roots.
internal sealed record Site(string File, string? Symbol = null, int Line = 0, int Column = 0);

internal sealed class SourceGraph(SourceIndex project)
{
    readonly IReadOnlyDictionary<string,string> files = project.Files;
    public readonly Dictionary<Site,HashSet<Site>> Edges = [];
    public readonly HashSet<Site> Methods = [];
    public readonly HashSet<string> Gaps = new(StringComparer.Ordinal);
    readonly Dictionary<ISymbol,Site> declarations = new(SymbolEqualityComparer.Default);

    static ISymbol Definition(ISymbol s) => (s is IMethodSymbol {ReducedFrom: {} m} ? m : s).OriginalDefinition;

    public void Build(string sdk, string root)
    {
        const string imports = """
            global using System;
            global using System.IO;
            global using System.Collections.Generic;
            global using System.Linq;
            global using System.Net.Http;
            global using System.Threading;
            global using System.Threading.Tasks;
            """;
        var options = CSharpParseOptions.Default.WithPreprocessorSymbols("NET10_0","NET","NET10_0_OR_GREATER","TRACE");
        var trees = project.Sources
            .Select(p=>CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root,p)),options,p)).ToArray();
        if (trees.Length==0) throw new InvalidDataException("Expected a project with C# sources");
        Gaps.UnionWith(project.Gaps);
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p=>Path.GetDirectoryName(p)==runtime).Append(sdk)
            .Concat(project.References.Select(p=>Path.Combine(root,p))).Select(p=>MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("Game",trees.Append(CSharpSyntaxTree.ParseText(imports,options)),
            refs,new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        foreach (var error in compilation.GetDiagnostics().Where(d=>d.Severity==DiagnosticSeverity.Error).Take(20))
            Gaps.Add(error.ToString());

        var members = new List<(SemanticModel model, SyntaxNode body, Site from)>();
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                if (node is not (BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or RecordDeclarationSyntax or
                    VariableDeclaratorSyntax {Parent.Parent: BaseFieldDeclarationSyntax})) continue;
                if (model.GetDeclaredSymbol(node) is not {} symbol) continue;
                var pos = symbol.Locations[0].GetLineSpan().StartLinePosition;
                var member = new Site(tree.FilePath,symbol.Name,pos.Line+1,pos.Character+1);
                declarations[Definition(symbol)]=member;
                Edges[member]=[];
                if (node is RecordDeclarationSyntax) continue;
                if (symbol is IMethodSymbol) Methods.Add(member);
                members.Add((model,node,member));
            }
        }
        // A file has a single writer for each member's outgoing edges. Keep
        // semantic analysis bounded even on workstations with many cores.
        Parallel.ForEach(members.GroupBy(x=>x.model),new ParallelOptions {MaxDegreeOfParallelism=4},group=>
        {
            foreach (var (model,body,from) in group) Bind(model,body,from);
        });
        AddImplementations();
        declarations.Clear(); // Avoid pinning the compilation for the lifetime of the MCP server.
    }

    void AddImplementations()
    {
        void Link(ISymbol? contract,ISymbol? implementation)
        {
            if (contract!=null && implementation!=null &&
                declarations.TryGetValue(Definition(contract),out var from) &&
                declarations.TryGetValue(Definition(implementation),out var to) && from!=to)
                Edges[from].Add(to);
        }
        var types=new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var symbol in declarations.Keys)
        {
            if (symbol.ContainingType is { } type) types.Add(type);
            if (symbol is IMethodSymbol method) Link(method.OverriddenMethod,method);
            if (symbol is IPropertySymbol prop) Link(prop.OverriddenProperty,prop);
        }
        foreach (var type in types)
            foreach (var iface in type.AllInterfaces.Where(i=>i.Locations.Any(l=>l.IsInSource)))
                foreach (var member in iface.GetMembers())
                    Link(member,type.FindImplementationForInterfaceMember(member));
    }

    void Gap(string message)
    {
        lock (Gaps) Gaps.Add(message);
    }

    void Bind(SemanticModel model,SyntaxNode body,Site from)
    {
        foreach (var node in body.DescendantNodes())
        {
            if (node is InvocationExpressionSyntax invocation)
            {
                if (model.GetSymbolInfo(node).Symbol is IMethodSymbol method)
                {
                    if (method.Name is "Resource" or "Document" && method.ContainingType?.ToDisplayString()=="Forge.GameContent" &&
                        method.Parameters[0].Type.SpecialType==SpecialType.System_String)
                        Resource(model,invocation,from);
                    if (project.External && method.Name=="GetManifestResourceStream" &&
                        method.ContainingType?.ToDisplayString()=="System.Reflection.Assembly")
                    {
                        if (invocation.ArgumentList.Arguments is [var arg] &&
                            model.GetConstantValue(arg.Expression) is {HasValue:true,Value:string key})
                        {
                            if (project.Embedded.TryGetValue(key,out var mapped))
                                foreach (var file in mapped) Edges[from].Add(new Site(file));
                            else Gap($"Missing embedded name {key} at {from.File}#{from.Symbol}");
                        }
                        else Gap("Dynamic embedded name at "+from.File+"#"+from.Symbol);
                        continue;
                    }
                    if (method.IsVirtual || method.IsAbstract || method.ContainingType?.TypeKind==TypeKind.Interface)
                        if (method.Locations.Any(l=>l.IsInSource)) Gap("Virtual dispatch at "+from.File+"#"+from.Symbol);
                    if (method.MethodKind==MethodKind.DelegateInvoke ||
                        (method.ContainingNamespace?.Name=="Reflection" && method.ContainingNamespace.ToDisplayString()=="System.Reflection"))
                        Gap("Indirect call at "+from.File+"#"+from.Symbol);
                }
                else if (!model.GetConstantValue(node).HasValue) Gap("Unresolved call at "+from.File+"#"+from.Symbol);
            }
            if (node is not (SimpleNameSyntax or BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax)) continue;
            if (model.GetSymbolInfo(node).Symbol is {} symbol && declarations.TryGetValue(Definition(symbol),out var to)
                && to!=from) Edges[from].Add(to);
        }
    }

    void Resource(SemanticModel model, InvocationExpressionSyntax call, Site owner)
    {
        var first = call.ArgumentList.Arguments.FirstOrDefault();
        if (first==null || model.GetConstantValue(first.Expression) is not {HasValue:true, Value:string relative})
        {
            Gap("Dynamic resource at "+owner.File+"#"+owner.Symbol);
            return;
        }
        var name = relative.Replace('\\','/').TrimEnd('/');
        var matches = files.Keys.Where(f=>f==name || f.StartsWith(name+"/",StringComparison.Ordinal)).ToArray();
        if (matches.Length==0) Gap("Missing resource "+name+" at "+owner.File+"#"+owner.Symbol);
        foreach (var path in matches) Edges[owner].Add(new Site(path));
    }

    public IEnumerable<Site> Resolve(string reference)
    {
        var parts = reference.Split('#',2);
        if (!files.ContainsKey(parts[0])) Gaps.Add("Missing catalog dependency "+parts[0]);
        if (parts.Length==1) return [new Site(parts[0])];
        var found = Edges.Keys.Where(k=>k.File==parts[0] && k.Symbol==parts[1]).ToArray();
        if (found.Length==0) Gaps.Add("Unknown member "+reference);
        if (found.Length>1) Gaps.Add("All overloads included for "+reference);
        return found;
    }

    // Breadth first, so each returned witness is a shortest path from a declared entry point.
    public Dictionary<Site,Site?> Walk(IEnumerable<Site> starts, ResourceGraph resources)
    {
        var via = new Dictionary<Site,Site?>();
        var pending = new Queue<Site>();
        foreach (var s in starts) if (via.TryAdd(s,null)) pending.Enqueue(s);
        while (pending.TryDequeue(out var current))
        {
            if (current.Symbol==null)
                foreach (var edge in resources.Direct(current.File))
                {
                    var child=new Site(edge.Target);
                    if (via.TryAdd(child,current)) pending.Enqueue(child);
                }
            if (Edges.TryGetValue(current,out var next))
                foreach (var s in next.OrderBy(s=>s.File,StringComparer.Ordinal).ThenBy(s=>s.Line).ThenBy(s=>s.Column))
                    if (via.TryAdd(s,current)) pending.Enqueue(s);
        }
        return via;
    }
}
