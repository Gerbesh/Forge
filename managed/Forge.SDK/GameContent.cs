using System.Collections.Concurrent;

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

    public T Resource<T>(string relative, Func<string,T> load) where T:class
    {
        if (Path.IsPathRooted(relative)) throw new ArgumentException("Expected a project-relative resource path");
        string path=Path.GetFullPath(Path.Combine(Root,relative));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(Root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Resource is outside project");
        return (T)resources.GetOrAdd((typeof(T),path),_=>new Lazy<object>(()=>load(path))).Value;
    }
}
