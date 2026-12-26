namespace Depot;

public sealed partial class World
{
    private readonly record struct Cell(int X, int Z)
    {
        public static Cell operator +(Cell a, Cell b) => new(a.X + b.X, a.Z + b.Z);
        public static Cell operator -(Cell a, Cell b) => new(a.X - b.X, a.Z - b.Z);
        public int Index() => (Z + 4) * Width + X + 8;
        public static Cell At(int index) => new(index % Width - 8, index / Width - 4);
    }

    private const int Width = 17, Height = 9, Area = Width * Height;
    private static readonly Cell[] Racks = Enumerable.Range(0, Area).Select(Cell.At).Where(IsRack).ToArray();
    private readonly Queue<Cell> _route = new();
    private bool _obstructed;
    private sealed record Search(Cell Start, Cell Goal, Cell Box, bool PositiveZ, int[] Path, bool Obstructed,
        int Expanded, int FallbackExpanded);
    private Search? _cachedSearch;
    private Cell PlanningStart => _progress == 0 ? _from : _from + _heading;

    public IEnumerable<(int X, int Z)> Walls => Racks.Select(c => (c.X, c.Z));
    public IEnumerable<(int X, int Z)> Route => _route.Select(c => (c.X, c.Z));
    public static uint WallId(int x, int z) => (uint)(100 + new Cell(x, z).Index());

    private static bool IsRack(Cell c) => (c.X == 0 && c.Z != 0)
        || (c.X is -4 or 4 && c.Z is -2 or -1 or 1 or 2);

    private static bool IsFloor(Cell c) => c.X is >= -8 and <= 8 && c.Z is >= -4 and <= 4
        && !IsRack(c) && !(c.Z == 0 && c.X is -7 or 7) // Pickup and delivery counters.
        && !(c.Z is -4 or 4 && c.X is -8 or -7 or 7 or 8); // Corner storage.

    public bool CanPlace(int x, int z)
    {
        var cell = new Cell(x, z);
        return IsFloor(cell) && cell != Pickup && cell != Destination && cell != _from
            && (_progress == 0 || cell != _from + _heading);
    }

    internal readonly record struct Approach(bool Free, bool Reachable, int? Steps);

    // Probe the same floor as the courier, without the planner's fallback through
    // crate 18. During a stride the next cell is already committed.
    internal Approach ProbeApproach(int x, int z)
    {
        var goal = new Cell(x, z);
        if (!IsFloor(goal) || goal == _box) return new(false, false, null);
        var start = PlanningStart;
        var path = _navigation.Search(new Forge.GridQuery(Width, Height, start.Index(), goal.Index(),
            index => index != _box.Index() && IsFloor(Cell.At(index))));
        return new(goal != _from && goal != start, path.Cells != null, path.Cells?.Length);
    }

    private void Plan(bool restoring = false)
    {
        _route.Clear();
        // A command may arrive halfway through a stride. Finish that edge before turning.
        if (_progress != 0) _route.Enqueue(PlanningStart);
        var search = SearchRoute();
        _obstructed = search.Obstructed;
        foreach (int index in search.Path)
        {
            var cell = Cell.At(index);
            if (cell == _box) break;
            _route.Enqueue(cell);
        }
        FaceNextCell(restoring);
        if (!restoring && Moving)
            Record("RoutePlanned", _obstructed ? "Crate 18 blocks every route. Approaching the last reachable cell."
                : Carrying ? "Route to the delivery counter is open." : "Route back to pickup is open.");
    }

    private void FaceNextCell(bool restoring = false)
    {
        if (_route.TryPeek(out var next))
        {
            _heading = next - _from;
            _blockedSince = null;
            return;
        }
        _heading = _box - _from;
        _blockedSince ??= Tick;
        if (!restoring)
            Record("Blocked", "Crate 18 blocks the route. Move it to let the courier continue.");
    }

    // The sample owns passability, order-specific tie breaks and the reason for a
    // blockage. The selected solver sees only an immutable four-neighbor grid query.
    private Search SearchRoute()
    {
        var start = PlanningStart;
        bool positiveZ = ((_seed ^ Order) & 1) == 0;
        if (_cachedSearch is { } cached && cached.Start == start && cached.Goal == Goal
            && cached.Box == _box && cached.PositiveZ == positiveZ)
            return cached;

        int crate = _box.Index();
        var query = new Forge.GridQuery(Width, Height, start.Index(), Goal.Index(),
            index => index != crate && IsFloor(Cell.At(index)), positiveZ);
        var primary = _navigation.Search(query);
        Forge.GridPath fallback = default;
        // Attribute the blockage to the crate only after proving the route exists without it.
        if (primary.Cells is null)
            fallback = _navigation.Search(query with { CanEnter = static index => IsFloor(Cell.At(index)) });
        var path = primary.Cells ?? fallback.Cells ?? throw new InvalidOperationException("Disconnected depot floor.");
        return _cachedSearch = new(start, Goal, _box, positiveZ, path, primary.Cells is null,
            primary.Expanded, fallback.Expanded);
    }

    // Report the query from the current planning cell, even after restoring mid-stride.
    // Search counters are observations and do not belong in a portable world snapshot.
    private object InspectSearch()
    {
        var search = _leg == Leg.None ? null : SearchRoute();
        return new
        {
            algorithm = _navigation.Id, expanded = search?.Expanded ?? 0,
            fallbackExpanded = search?.FallbackExpanded ?? 0, remainingCells = _route.Count,
            reachable = search is null ? (bool?)null : !_obstructed
        };
    }
}
