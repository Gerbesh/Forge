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
public record ActionSpec(string Id, string Title, string Key, bool TakesCell = false)
{
    // Keep the existing constructor and deconstruction ABI for compiled games.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TakesPath { get; init; }
}
public record Input(string Action, int X = 0, int Z = 0, JsonElement? Data = null);

/// <summary>Game-owned simulation. Factories must produce independent worlds.
/// Restore must also work on a fresh instance, before Start.</summary>
public interface ISimulation
{
    void Start(int seed);
    long Tick { get; }
    void Step(long tick);
    void Apply(Input input);
    byte[] Save();
    void Restore(byte[] snapshot);
    string Hash();
    object Inspect(uint id);
}

public interface IGame : ISimulation
{
    // Keep the original interface slots: already compiled clients call
    // IGame.Inspect, etc. The CLR won't look those up on a base interface.
    new void Start(int seed);
    new long Tick { get; }
    new void Step(long tick);
    new void Apply(Input input);
    new byte[] Save();
    new void Restore(byte[] snapshot);
    new string Hash();
    new object Inspect(uint id);
    void ISimulation.Start(int seed) => Start(seed);
    long ISimulation.Tick => Tick;
    void ISimulation.Step(long tick) => Step(tick);
    void ISimulation.Apply(Input input) => Apply(input);
    byte[] ISimulation.Save() => Save();
    void ISimulation.Restore(byte[] snapshot) => Restore(snapshot);
    string ISimulation.Hash() => Hash();
    object ISimulation.Inspect(uint id) => Inspect(id);

    bool Flat => false;
    Input? PickAction(uint id) => null;
    void Configure(GameContent content) { }
    Vertex[] Triangles(uint selected, int lod) => Triangles(selected);
    GameInfo Info { get; }
    IReadOnlyList<ActionSpec> Actions { get; }
    bool CanApply(string id) => true;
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
