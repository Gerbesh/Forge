using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Forge;

// Blittable, triangle list in world space. Colour is sRGB in [0,1].
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct Vertex(Vector3 Position, Vector3 Normal, Vector3 Color, uint Id);

public readonly record struct Cell(int X, int Z);
public record Shot(Vector3 Focus, Vector3 Offset, float Span);
public record GameInfo(string Name, uint Actor, uint Cargo, uint Target, Shot Camera, string Goal);
public record ActionSpec(string Id, string Title, string Key, bool TakesCell = false);
public record Input(string Action, int X = 0, int Z = 0, JsonElement? Data = null);

// Instances must be independent. No graphics device is required to replay a game.
public interface IGame
{
    bool Flat => false;
    Input? PickAction(uint id) => null;
    void Configure(GameContent content) { }
    Vertex[] Triangles(uint selected, int lod) => Triangles(selected);
    GameInfo Info { get; }
    IReadOnlyList<ActionSpec> Actions { get; }
    bool CanApply(string id) => true;
    void Start(int seed);
    long Tick { get; }
    void Step(long tick);
    void Apply(Input input);
    byte[] Save();
    void Restore(byte[] snapshot);
    string Hash();
    object Inspect(uint id);
    Vertex[] Triangles(uint selected);
    Cell? PickCell(uint id);
    Input? Place(Cell cell);
    string Label(uint id);
    string Status { get; }
    string Hint { get; }
    int Score { get; }
    bool Active { get; }
    bool Waiting => false;
}
