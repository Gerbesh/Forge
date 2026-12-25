using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Forge.Impact;

// Keep overloads distinct even on a single line. Names alone are only used for catalog roots.
internal sealed record Site(string File, string? Symbol = null, int Line = 0, int Column = 0);

internal sealed class SourceGraph(IReadOnlyDictionary<string,string> files)
{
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
        var trees = files.Keys.Where(p=>p.StartsWith("code/") && p.EndsWith(".cs"))
            .Select(p=>CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root,p)),options,p)).ToArray();
        if (trees.Length==0) throw new InvalidDataException("Expected a source project with code/*.cs");
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p=>Path.GetDirectoryName(p)==runtime).Append(sdk).Select(p=>MetadataReference.CreateFromFile(p));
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
        foreach (var (model,body,from) in members)
        {
            foreach (var node in body.DescendantNodes())
            {
                if (node is InvocationExpressionSyntax invocation)
                {
                    if (model.GetSymbolInfo(node).Symbol is IMethodSymbol method)
                    {
                        if (method.ContainingType?.ToDisplayString()=="Forge.GameContent" && method.Name=="Resource")
                            Resource(model,invocation,from);
                        if (method.IsVirtual || method.IsAbstract || method.ContainingType?.TypeKind==TypeKind.Interface)
                            if (method.Locations.Any(l=>l.IsInSource)) Gaps.Add("Virtual dispatch at "+from.File+"#"+from.Symbol);
                        if (method.MethodKind==MethodKind.DelegateInvoke || method.ContainingNamespace?.ToDisplayString()=="System.Reflection")
                            Gaps.Add("Indirect call at "+from.File+"#"+from.Symbol);
                    }
                    else if (!model.GetConstantValue(node).HasValue) Gaps.Add("Unresolved call at "+from.File+"#"+from.Symbol);
                }
                if (node is not (SimpleNameSyntax or BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax)) continue;
                if (model.GetSymbolInfo(node).Symbol is {} symbol && declarations.TryGetValue(Definition(symbol),out var to)
                    && to!=from) Edges[from].Add(to);
            }
        }
    }

    void Resource(SemanticModel model, InvocationExpressionSyntax call, Site owner)
    {
        var first = call.ArgumentList.Arguments.FirstOrDefault();
        if (first==null || model.GetConstantValue(first.Expression) is not {HasValue:true, Value:string relative})
        {
            Gaps.Add("Dynamic resource at "+owner.File+"#"+owner.Symbol);
            return;
        }
        var name = relative.Replace('\\','/').TrimEnd('/');
        var matches = files.Keys.Where(f=>f==name || f.StartsWith(name+"/",StringComparison.Ordinal)).ToArray();
        if (matches.Length==0) Gaps.Add("Missing resource "+name+" at "+owner.File+"#"+owner.Symbol);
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
    public Dictionary<Site,Site?> Walk(IEnumerable<Site> starts)
    {
        var via = new Dictionary<Site,Site?>();
        var pending = new Queue<Site>();
        foreach (var s in starts) if (via.TryAdd(s,null)) pending.Enqueue(s);
        while (pending.TryDequeue(out var current))
            if (Edges.TryGetValue(current,out var next))
                foreach (var s in next.OrderBy(s=>s.File,StringComparer.Ordinal).ThenBy(s=>s.Line).ThenBy(s=>s.Column))
                    if (via.TryAdd(s,current)) pending.Enqueue(s);
        return via;
    }
}
