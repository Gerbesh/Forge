using System.Security.Cryptography;
using System.Text.Json;
using Depot;

namespace Forge.Server;

// The authority thread owns both credentials and simulation state. A successful resume
// replaces the old connection immediately, even if its TCP socket is still open.
internal sealed class Authority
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

    private sealed record Receipt(string Id, Input Input, long Issued, long At, long Revision);
    private readonly Seat _player = new(), _control = new();
    private readonly Session _game;
    private readonly bool _manual, _durable;
    private readonly Dictionary<string, Receipt> _accepted = new(StringComparer.Ordinal);
    private readonly List<Receipt> _history = new();

    public Authority(bool manual, ServerState state)
    {
        _manual = manual;
        _durable = state.Durable;
        _game = state.Game;
        // The core journal is the source of truth for both pending and completed requests.
        // Its cursor is one-based when computing the original acceptance revision.
        foreach (var row in _game.Dump().GetProperty("tracks").GetProperty("A").GetProperty("log").EnumerateArray())
        {
            string id = row.GetProperty("key").GetString()!;
            var input = row.GetProperty("input").Deserialize<Input>(Wire.Json);
            if (!ValidId(id) || input is null || input.Data != null || input.Action switch
                {
                    "move" => input.X is < -8 or > 8 || input.Z is < -4 or > 4,
                    "clear" or "block" or "dispatch" => input.X != 0 || input.Z != 0,
                    _ => true
                }) throw new StateError("invalid_state");
            Remember(id, input, row.GetProperty("issued").GetInt64(), row.GetProperty("at").GetInt64());
        }
    }

    private static bool ValidId(string id) => id.Length is >= 1 and <= 64
        && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    private void Remember(string id, Input input, long issued, long at)
    {
        var entry = new Receipt(id, input, issued, at, issued + _history.Count + 1);
        _accepted.Add(id, entry);
        _history.Add(entry);
    }

    public bool Stopping { get; private set; }
    public object Bootstrap(int port) => new
    {
        protocol = 1, address = "127.0.0.1", port, playerKey = _player.Ticket, controlKey = _control.Ticket,
        manual = _manual, durable = _durable, contract = _game.Contract,
        hz = _game.Hz, seed = Protocol.Seed, maxBytes = Protocol.Limit
    };

    public void Elapse(long steps)
    {
        if (!_manual && !Stopping && steps > 0 && (_game.Game.Active || Pending > 0)) _game.Advance(steps);
    }

    private int Pending => _game.Head().GetProperty("pending").GetInt32();

    private object State()
    {
        // The player receives the gameplay view, not the debug history or source locations.
        var view = JsonSerializer.SerializeToElement(_game.Game.Inspect(0), Wire.Json);
        return new
        {
            _game.Revision, _game.Game.Tick, hash = _game.Game.Hash(), delivered = _game.Game.Score,
            pending = Pending, _game.Rejection,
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
                    if (!_manual) throw new RequestError("automatic_clock");
                    request.Fields("op", "expected", "steps");
                    if (request.Number("expected") != _game.Revision) throw new RequestError("stale_revision");
                    _game.Advance(request.Number("steps", 1, 1200));
                    return new { ok = true, world = State() };
                case "replay":
                    request.Fields("op");
                    var cold = _game.Read(_game.Branch, cold: true);
                    return new { ok = true, hash = cold.Hash(), cold.Tick, matched = cold.Hash() == _game.Game.Hash() };
                case "history":
                    request.Fields("op", "cursor");
                    int cursor = request.TryGetProperty("cursor", out _)
                        ? (int)request.Number("cursor", 0, _history.Count) : 0;
                    var entries = _history.Skip(cursor).Take(8).Select(entry => new
                    {
                        entry.Id, entry.Input.Action, entry.Input.X, entry.Input.Z, entry.Issued, entry.At,
                        acceptedRevision = entry.Revision, pending = entry.At > _game.Game.Tick
                    }).ToArray();
                    return new { ok = true, entries, next = cursor + entries.Length, total = _history.Count };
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
        request.Fields("op", "action", "x", "z", "id", "expected", "at");
        string id = request.Text("id");
        if (!ValidId(id)) throw new RequestError("bad_request");
        long expected = request.Number("expected", 0, 10_000_000_000L + ServerState.MaxCommands);
        long? at = request.TryGetProperty("at", out _) ? request.Number("at") : null;
        var input = request.Action();
        if (_accepted.TryGetValue(id, out var previous))
        {
            if (previous.Input != input || (at ?? previous.Issued) != previous.At) throw new RequestError("id_conflict");
        }
        else
        {
            if (expected != _game.Revision) throw new RequestError("stale_revision");
            if (_accepted.Count >= ServerState.MaxCommands) throw new RequestError("session_full");
            if (at < _game.Game.Tick) throw new RequestError("past_tick");
        }
        var result = _game.Submit(input, id, expected, at);
        bool duplicate = result.GetProperty("duplicate").GetBoolean();
        if (!duplicate) Remember(id, input, _game.Game.Tick, result.GetProperty("at").GetInt64());
        return new
        {
            ok = true, id, duplicate, at = result.GetProperty("at"),
            acceptedRevision = _accepted[id].Revision, world = State()
        };
    }

}
