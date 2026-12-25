using System.Security.Cryptography;
using System.Text.Json;
using Depot;

namespace Forge.Server;

// The authority thread owns both credentials and simulation state. A successful resume
// replaces the old connection immediately, even if its TCP socket is still open.
internal sealed class Authority(bool manual) : IDisposable
{
    private sealed class Seat
    {
        private byte[]? _ticket = RandomNumberGenerator.GetBytes(32);
        private byte[]? _resume;
        public long Owner { get; private set; }
        public string Ticket => Convert.ToHexString(_ticket!);

        public string Claim(long connection, bool resume, string key)
        {
            var expected = resume ? _resume : _ticket;
            if (expected is null || key.Length != 64 || !key.All(char.IsAsciiHexDigit)
                || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(key), expected))
                throw new RequestError("unauthorized");
            CryptographicOperations.ZeroMemory(expected);
            _ticket = null;
            _resume = RandomNumberGenerator.GetBytes(32);
            Owner = connection;
            return Convert.ToHexString(_resume);
        }
    }

    private readonly Seat _player = new(), _control = new();
    private readonly Session _game = new(() => new Warehouse(), "depot-server-v1", "depot",
        World.TicksPerSecond, Protocol.Seed);
    private readonly Dictionary<string, (Input Input, long Revision)> _accepted = new(StringComparer.Ordinal);
    public bool Stopping { get; private set; }
    public object Bootstrap(int port) => new
    {
        protocol = 1, address = "127.0.0.1", port, playerKey = _player.Ticket, controlKey = _control.Ticket,
        manual, hz = _game.Hz, seed = Protocol.Seed, maxBytes = Protocol.Limit
    };

    public void Elapse(long steps)
    {
        if (!manual && !Stopping && _game.Game.Active && steps > 0) _game.Advance(steps);
    }

    private object State()
    {
        // The player receives the gameplay view, not the debug history or source locations.
        var view = JsonSerializer.SerializeToElement(_game.Game.Inspect(0), Wire.Json);
        return new
        {
            _game.Revision, _game.Game.Tick, hash = _game.Game.Hash(), delivered = _game.Game.Score,
            state = view.GetProperty("state"), carrying = view.GetProperty("carrying"),
            courierX = view.GetProperty("courierX"), courierZ = view.GetProperty("courierZ"),
            boxX = view.GetProperty("boxX"), boxZ = view.GetProperty("boxZ"), blockedBy = view.GetProperty("blockedBy")
        };
    }

    public object Process(long connection, byte[] bytes)
    {
        try
        {
            if (Stopping) throw new RequestError("stopping");
            using var document = Protocol.Parse(bytes);
            var request = document.RootElement;
            var op = request.Text("op");
            bool player = _player.Owner == connection, control = _control.Owner == connection;
            if (op is "join" or "resume")
            {
                if (player || control) throw new RequestError("already_joined");
                request.Fields("op", "role", "key");
                string role = request.Text("role");
                Seat seat = role switch
                {
                    "player" => _player, "control" => _control, _ => throw new RequestError("unauthorized")
                };
                string sessionKey = seat.Claim(connection, op == "resume", request.Text("key"));
                return new { ok = true, role, sessionKey, world = State() };
            }
            if (!player && !control) throw new RequestError("unauthorized");
            if (op == "status")
            {
                request.Fields("op");
                return new { ok = true, world = State() };
            }
            if (player && op == "command") return Command(request);
            if (!control) throw new RequestError("forbidden");
            switch (op)
            {
                case "tick":
                    if (!manual) throw new RequestError("automatic_clock");
                    request.Fields("op", "expected", "steps");
                    if (request.Number("expected") != _game.Revision) throw new RequestError("stale_revision");
                    _game.Advance(request.Number("steps", 1, 1200));
                    return new { ok = true, world = State() };
                case "replay":
                    request.Fields("op");
                    var cold = _game.Read(_game.Branch, cold: true);
                    return new { ok = true, hash = cold.Hash(), cold.Tick, matched = cold.Hash() == _game.Game.Hash() };
                case "shutdown":
                    request.Fields("op");
                    Stopping = true;
                    return new { ok = true };
                default: throw new RequestError("forbidden");
            }
        }
        catch (RequestError e) { return new { ok = false, error = e.Message }; }
        catch (JsonException) { return new { ok = false, error = "bad_request" }; }
        catch (ArgumentException) { return new { ok = false, error = "invalid_command" }; }
        catch (InvalidOperationException) { return new { ok = false, error = "command_rejected" }; }
    }

    private object Command(JsonElement request)
    {
        request.Fields("op", "action", "x", "z", "id", "expected");
        string id = request.Text("id");
        if (id.Length is < 1 or > 64 || id.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-')))
            throw new RequestError("bad_request");
        long expected = request.Number("expected");
        var input = request.Action();
        if (_accepted.TryGetValue(id, out var previous))
        {
            if (previous.Input != input) throw new RequestError("id_conflict");
        }
        else
        {
            if (expected != _game.Revision) throw new RequestError("stale_revision");
            if (_accepted.Count >= 4096) throw new RequestError("session_full");
        }
        var result = _game.Submit(input, id, expected);
        bool duplicate = result.GetProperty("duplicate").GetBoolean();
        if (!duplicate) _accepted.Add(id, (input, _game.Revision));
        return new
        {
            ok = true, id, duplicate, at = result.GetProperty("at"),
            acceptedRevision = _accepted[id].Revision, world = State()
        };
    }

    public void Dispose() => _game.Dispose();
}
