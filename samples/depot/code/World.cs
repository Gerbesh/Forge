namespace Depot;

/// <summary>One warehouse. The host supplies absolute fixed ticks, never frame deltas.</summary>
public sealed partial class World
{
    public const int TicksPerSecond = 20;
    public const int TicksPerCell = 8;
    private const uint PickupId = 1, DeskId = 2, CourierId = 7, BoxId = 18;
    private static readonly Cell Pickup = new(-6, 0), Destination = new(6, 0);
    private static readonly Cell Gate = new(0, 0), Parking = new(-3, -3);
    private static readonly Cell East = new(1, 0);

    private enum Leg { None, Collect, Deliver }
    private readonly int _seed;
    private Leg _leg;
    private Cell _from = Pickup;
    private Cell _heading = East;
    private int _progress;
    private Cell _box = Gate;
    private long? _blockedSince;

    private readonly Forge.IGridNavigation _navigation;

    private World(int seed, string navigation)
    {
        _seed = seed;
        _navigation = Forge.GridNavigation.Create(navigation);
    }

    public static World Create(int seed = 42, string navigation = "bfs")
    {
        var world = new World(seed, navigation);
        world.Record("Ready", "Dispatch the first parcel at the pickup counter.");
        return world;
    }

    public long Tick { get; private set; }
    public int Delivered { get; private set; }
    public bool Carrying => _leg == Leg.Deliver;
    public bool Moving => _leg != Leg.None && _blockedSince is null;
    public float CourierX => _from.X + _heading.X * _progress / (float)TicksPerCell;
    public float CourierZ => _from.Z + _heading.Z * _progress / (float)TicksPerCell;
    public float Facing => MathF.Atan2(_heading.X, _heading.Z);
    public int BoxX => _box.X;
    public int BoxZ => _box.Z;
    public string State => _blockedSince.HasValue ? "Blocked" : Moving ? "Walking"
        : Delivered > 0 ? "Delivered" : "Idle";
    private int Order => _leg == Leg.None ? Delivered : Delivered + 1;
    private Cell Goal => Carrying ? Destination : Pickup;
    private uint? Target => _leg == Leg.None ? null : Carrying ? DeskId : PickupId;

    public void Command(string action, int x = 0, int z = 0)
    {
        switch (action)
        {
            case "dispatch":
                BeginOrder();
                Plan();
                return;
            case "block": MoveBox(Gate); return;
            case "clear": MoveBox(Parking); return;
            case "move": MoveBox(new(x, z)); return;
            default: throw new ArgumentException($"Unknown depot action '{action}'.", nameof(action));
        }
    }

    private void BeginOrder()
    {
        if (_leg != Leg.None)
            throw new InvalidOperationException("У курьера уже есть заказ. Дождитесь доставки.");
        if (Delivered == int.MaxValue)
            throw new InvalidOperationException("Закончились номера заказов.");
        _leg = _from == Pickup ? Leg.Deliver : Leg.Collect;
        Record("Dispatched", Carrying ? "Parcel collected at pickup." : "Returning to collect a new parcel.");
    }

    private void MoveBox(Cell destination)
    {
        if (_box == destination) return;
        if (!CanPlace(destination.X, destination.Z))
            throw new ArgumentException("Выберите свободную клетку пола для ящика.");
        _box = destination;
        Record("CrateMoved", _box == Gate ? "Crate placed in the only gate." : "Crate moved to a free cell.");
        if (_leg != Leg.None) Plan();
    }

    /// <summary>Advance to the requested tick, stopping at every arrival, including on long runs.</summary>
    public void Step(long tick)
    {
        if (tick < Tick) throw new ArgumentOutOfRangeException(nameof(tick), "Restore a snapshot to rewind.");
        while (Tick < tick && Moving)
        {
            int elapsed = (int)Math.Min(tick - Tick, TicksPerCell - _progress);
            Tick += elapsed;
            _progress += elapsed;
            if (_progress < TicksPerCell) break;

            _from = _route.Dequeue();
            _progress = 0;
            if (_via.TryPeek(out var point) && point == _from)
            {
                _via.Dequeue();
                _cachedSearch = null;
            }
            if (_from == Goal) Arrive();
            else FaceNextCell();
        }
        // Idle, blocked and completed orders have no scheduled background work.
        Tick = tick;
    }

    private void Arrive()
    {
        if (_leg == Leg.Collect)
        {
            _leg = Leg.Deliver;
            Record("Collected", "The courier picked up the parcel for this order.");
            Plan();
            return;
        }

        ++Delivered;
        _leg = Leg.None;
        _heading = East;
        Record("Delivered", "The delivery counter accepted the parcel.");
    }
}
