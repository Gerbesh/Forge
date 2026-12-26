using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge;

// Immutable project input for one installed version of the game.
// A resource is shared by the independent worlds built from this version.
public sealed class GameContent
{
    readonly ConcurrentDictionary<(Type,string), Lazy<object>> resources = new();
    public string Root { get; }
    public string Navigation { get; }
    public string Locale { get; }
    readonly IReadOnlyDictionary<string,string> labels;
    public string Text(string key) => labels.TryGetValue(key,out var text) ? text : throw new InvalidDataException($"Missing {Locale} key: {key}");

    public GameContent(string root, string navigation, string locale, IReadOnlyDictionary<string,string> labels)
    {
        Root=Path.GetFullPath(root);
        Navigation=navigation;
        Locale=locale;
        this.labels=labels;
    }

    static readonly JsonSerializerOptions Documents = new()
    {
        PropertyNamingPolicy=JsonNamingPolicy.CamelCase, AllowDuplicateProperties=false,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters=true,
        RespectNullableAnnotations=true
    };

    /// <summary>Strict JSON shared across worlds owned by the same installed version.</summary>
    public T Document<T>(string relative) where T:class
    {
        ResourceGraph.Local(Root,relative,true);
        return Resource(relative, path =>
        {
            try
            {
                using var input=File.OpenRead(path);
                return JsonSerializer.Deserialize<T>(input,Documents) ??
                    throw new InvalidDataException($"Empty resource: {relative}");
            }
            catch (JsonException ex) { throw new InvalidDataException($"{relative}: {ex.Message}",ex); }
        });
    }

    public T Document<T>(ResourceReference reference) where T:class => Document<T>(reference.Path);

    /// <summary>Load a packed resource referenced by a structured project document.</summary>
    public T Resource<T>(ResourceReference reference, Func<string,T> load) where T:class
    {
        ResourceGraph.Local(Root,reference.Path,true);
        return Resource(reference.Path,load);
    }

    public T Resource<T>(string relative, Func<string,T> load) where T:class
    {
        if (Path.IsPathRooted(relative)) throw new ArgumentException("Expected a project-relative resource path");
        string path=Path.GetFullPath(Path.Combine(Root,relative));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(Root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Resource is outside project");
        return (T)resources.GetOrAdd((typeof(T),path),_=>new Lazy<object>(()=>load(path))).Value;
    }
}
