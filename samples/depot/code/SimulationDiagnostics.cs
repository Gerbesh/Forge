using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Depot;

public sealed partial class World
{
    private const int Schema = 1, HistoryLimit = 64;
    private sealed record Decision(long Tick, int Order, string Event, string Reason,
        Cell From, Cell Crate, uint? Target);
    private readonly Queue<Decision> _history = new();

    private void Record(string action, string reason)
    {
        if (_history.Count == HistoryLimit) _history.Dequeue();
        _history.Enqueue(new(Tick, Order, action, reason, _from, _box, Target));
    }

    // The path is derived from the floor, crate, order and current edge. Store only
    // integer simulation data, including the edge fraction at the snapshot tick.
    private sealed record Snapshot(int Schema, int Seed, long Tick, int Delivered, Leg Leg,
        Cell From, Cell Heading, int Progress, Cell Crate, long? BlockedSince, Decision[] History,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Cell[]? Via = null);
    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public byte[] Save() => JsonSerializer.SerializeToUtf8Bytes(new Snapshot(Schema, _seed, Tick, Delivered,
        _leg, _from, _heading, _progress, _box, _blockedSince, _history.ToArray(), _via.Count == 0 ? null : _via.ToArray()), Format);

    public string Hash() => Convert.ToHexStringLower(SHA256.HashData(Save()));

    public static World Restore(byte[] snapshot, string navigation = "bfs")
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Snapshot data;
        try
        {
            data = JsonSerializer.Deserialize<Snapshot>(snapshot, Format)
                ?? throw new InvalidDataException("Empty depot snapshot.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid depot snapshot JSON.", error);
        }
        if (data.Schema != Schema)
            throw new InvalidDataException($"Unsupported depot snapshot schema {data.Schema}.");
        var world = new World(data.Seed, navigation)
        {
            Tick = data.Tick, Delivered = data.Delivered, _leg = data.Leg, _from = data.From,
            _heading = data.Heading, _progress = data.Progress, _box = data.Crate, _blockedSince = data.BlockedSince
        };
        world.ValidateSnapshot();
        if (data.Via is { } via)
        {
            if (data.Leg == Leg.None || via.Length is 0 or > Forge.GridRoute.Limit ||
                world.PlanningStart == world.Goal || (data.Progress == 0 && via[0] == data.From))
                throw new InvalidDataException("Invalid route progress.");
            for (int i = 0; i < via.Length; i++)
            {
                if (!IsFloor(via[i]) || via[i] == world.Goal || (i > 0 && via[i] == via[i-1]))
                    throw new InvalidDataException("Invalid route waypoint.");
                world._via.Enqueue(via[i]);
            }
        }
        if (data.History is not { Length: > 0 and <= HistoryLimit })
            throw new InvalidDataException("Missing or excessive depot history.");
        long last = 0;
        foreach (var decision in data.History)
        {
            if (decision is null || decision.Tick < last || decision.Tick > data.Tick
                || decision.Order < 0 || decision.Order > world.Order || string.IsNullOrEmpty(decision.Event)
                || string.IsNullOrEmpty(decision.Reason) || !IsFloor(decision.From) || !IsFloor(decision.Crate))
                throw new InvalidDataException("Invalid depot decision.");
            world._history.Enqueue(decision);
            last = decision.Tick;
        }
        if (data.Leg != Leg.None) world.Plan(restoring: true);
        if (world._blockedSince != data.BlockedSince || world._heading != data.Heading)
            throw new InvalidDataException("Courier and planned route disagree.");
        return world;
    }

    private void ValidateSnapshot()
    {
        if (Tick < 0 || Delivered < 0 || !Enum.IsDefined(_leg) || !IsFloor(_from)
            || _progress is < 0 or >= TicksPerCell || _progress > Tick
            || _heading is not ({ X: 0, Z: -1 or 1 } or { X: -1 or 1, Z: 0 })
            || !CanPlace(BoxX, BoxZ) || (_progress > 0 && !IsFloor(_from + _heading))
            || (_blockedSince is long since && (since < 0 || since > Tick || _progress != 0)))
            throw new InvalidDataException("Invalid depot coordinates, time or order.");
        if (_leg == Leg.None)
        {
            if (_from != (Delivered == 0 ? Pickup : Destination) || _progress != 0
                || _blockedSince.HasValue || _heading != East)
                throw new InvalidDataException("Inactive courier must be at a counter.");
        }
        else if (_from == Goal || Delivered == int.MaxValue || (_leg == Leg.Collect && Delivered == 0))
            throw new InvalidDataException("Invalid active delivery.");
    }

    private static float[] Point(float x, float z) => [x, 0, z];

    public object Inspect(uint id)
    {
        const string navigation = "code/SimulationNavigation.cs#Plan";
        const string orders = "code/World.cs#Command";
        if (id is 0 or CourierId)
        {
            return new
            {
                id, kind = id == 0 ? "world" : "courier", entity = id == 0 ? null : "depot.courier",
                tick = Tick, state = State, delivered = Delivered,
                seed = _seed, order = Order, leg = _leg.ToString(), target = Target,
                courierX = CourierX, courierZ = CourierZ, boxX = BoxX, boxZ = BoxZ, carrying = Carrying,
                moving = Moving, facing = Facing, position = Point(CourierX, CourierZ),
                route = _route.Select(c => Point(c.X, c.Z)).ToArray(),
                via = _via.Select(c => new[] { c.X, c.Z }).ToArray(),
                search = InspectSearch(),
                navigation = _blockedSince.HasValue ? "blocked" : _obstructed ? "approaching_obstacle"
                    : Moving ? "open" : "idle",
                blockedBy = _obstructed ? (uint?)BoxId : null,
                blockedSeconds = _blockedSince is long since ? (Tick - since) / (double)TicksPerSecond : 0,
                reason = _history.Last().Reason, source = _leg != Leg.None ? navigation : orders,
                history = _history.Select(d => new
                {
                    tick = d.Tick, order = d.Order, action = d.Event, reason = d.Reason,
                    from = Point(d.From.X, d.From.Z), crate = Point(d.Crate.X, d.Crate.Z), target = d.Target
                }).ToArray()
            };
        }
        if (id == BoxId)
            return new
            {
                id, kind = "crate", entity = "depot.crate", position = Point(BoxX, BoxZ), atGate = _box == Gate,
                blocking = _obstructed ? (uint?)CourierId : null,
                reason = _obstructed ? "Crate 18 blocks every route to the current target."
                    : _box == Gate ? "The gate is closed." : "Crate occupies one floor cell.",
                source = navigation
            };
        if (id is PickupId or DeskId)
        {
            int side = id == PickupId ? -1 : 1;
            return new
            {
                id, kind = id == PickupId ? "pickup" : "delivery", entity = id == PickupId ? "depot.pickup" : "depot.desk",
                position = Point(7 * side, 0),
                access = Point(6 * side, 0), targetOf = Target == id ? (uint?)CourierId : null,
                delivered = Delivered, source = "code/World.cs#Arrive"
            };
        }
        foreach (var rack in Racks)
            if (id == WallId(rack.X, rack.Z))
                return new { id, kind = "rack", position = Point(rack.X, rack.Z), source = "code/SimulationNavigation.cs#IsRack" };
        throw new ArgumentException($"Unknown depot entity {id}.", nameof(id));
    }
}
