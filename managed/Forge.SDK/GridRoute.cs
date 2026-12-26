using System.Numerics;
using System.Text.Json;

namespace Forge;

/// <summary>A bounded, ordered list of integer [x,z] points in Input.Data. The
/// game owns pathfinding, validation of terrain, progress and command effects.</summary>
public static class GridRoute
{
    public const int Limit = 64;

    public static Input Create(string action, IReadOnlyList<Cell> via)
    {
        if (via.Count > Limit) throw new ArgumentException($"At most {Limit} waypoints");
        var pairs = new int[via.Count][];
        for (int i = 0; i < via.Count; i++)
        {
            var c = via[i];
            if (i > 0 && c == via[i - 1]) throw new ArgumentException("Repeated adjacent waypoints");
            pairs[i] = [c.X, c.Z];
        }
        return new Input(action, Data: JsonSerializer.SerializeToElement(pairs));
    }

    public static Cell[] Read(Input input)
    {
        if (input.X != 0 || input.Z != 0 || input.Data is not { } data)
            throw new ArgumentException("Expected waypoints without a separate cell");
        return Read(data);
    }

    public static Cell[] Read(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > Limit)
            throw new ArgumentException($"Expected an array of up to {Limit} waypoints");
        var result = new Cell[data.GetArrayLength()];
        int i = 0;
        foreach (var pair in data.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2 ||
                pair[0].ValueKind != JsonValueKind.Number || !pair[0].TryGetInt32(out int x) ||
                pair[1].ValueKind != JsonValueKind.Number || !pair[1].TryGetInt32(out int z))
                throw new ArgumentException("Each waypoint must be an integer pair [x,z]");
            result[i] = new Cell(x, z);
            if (i > 0 && result[i] == result[i - 1]) throw new ArgumentException("Repeated adjacent waypoints");
            i++;
        }
        return result;
    }
}

/// <summary>Optional authoring surface. Cell centres map to (x,0,z) in the world.
/// Preview must leave the simulation unchanged, including pending decisions.</summary>
public interface IGridRouteEditor
{
    string RouteAction { get; }
    RoutePreview PreviewRoute(IReadOnlyList<Cell> via);
}

public sealed record RoutePreview(Vector3 Start, Cell[] Path, Cell Goal, Cell? BlockedBy)
{
    /// <summary>Hypothetical suffix starting at the obstacle if it were removed.
    /// The simulation must follow only Path while the obstacle remains.</summary>
    public Cell[] BeyondObstacle { get; init; } = [];
}
