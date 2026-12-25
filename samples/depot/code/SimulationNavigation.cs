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

    private const int Width = 17, Area = Width * 9;
    private static readonly Cell[] Racks = Enumerable.Range(0, Area).Select(Cell.At).Where(IsRack).ToArray();
    private readonly Queue<Cell> _route = new();
    private bool _obstructed;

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

    private void Plan(bool restoring = false)
    {
        _route.Clear();
        var start = _from;
        // A command may arrive halfway through a stride. Finish that edge before turning.
        if (_progress != 0)
        {
            start += _heading;
            _route.Enqueue(start);
        }

        var path = FindPath(start, Goal, _box);
        _obstructed = path is null;
        if (_obstructed)
        {
            // Only attribute a blockage to the crate if removing it actually opens a path.
            path = FindPath(start, Goal, null) ?? throw new InvalidOperationException("Disconnected depot floor.");
        }
        foreach (var cell in path!)
        {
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

    // Breadth-first search with explicit tie breaking. Equal detours depend on the seed
    // and order number, never on a worker's scheduling or a collection's hash order.
    private Cell[]? FindPath(Cell start, Cell goal, Cell? avoid)
    {
        int side = ((_seed ^ Order) & 1) == 0 ? 1 : -1;
        ReadOnlySpan<Cell> neighbors = [East, new(-1, 0), new(0, side), new(0, -side)];
        Span<int> previous = stackalloc int[Area];
        previous.Fill(-1);
        Span<int> open = stackalloc int[Area];
        int count = 1;
        open[0] = start.Index();
        previous[open[0]] = open[0];
        for (int i = 0; i < count; ++i)
        {
            var cell = Cell.At(open[i]);
            if (cell == goal)
            {
                var path = new List<Cell>();
                for (int j = open[i]; j != open[0]; j = previous[j])
                    path.Add(Cell.At(j));
                path.Reverse();
                return path.ToArray();
            }
            foreach (var delta in neighbors)
            {
                var next = cell + delta;
                if (!IsFloor(next) || next == avoid || previous[next.Index()] != -1) continue;
                previous[next.Index()] = open[i];
                open[count++] = next.Index();
            }
        }
        return null;
    }
}
