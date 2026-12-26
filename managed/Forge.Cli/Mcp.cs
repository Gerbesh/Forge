using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Forge;

/// <summary>Local JSON-RPC endpoint. The host chooses the project and session before starting it.</summary>
internal sealed class Mcp(IReadOnlyList<ActionSpec> actions)
{
    const string Current = "2026-07-28";
    const string Prefix = "io.modelcontextprotocol/";
    const long MaxTick = 10_000_000_000;
    static readonly string[] Legacy = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    static readonly string[] Versions = [Current, .. Legacy];
    static readonly object Server = new { name = "forge", version = "0.4.0" };
    static readonly object Capabilities = new { tools = new { listChanged = false } };
    static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    // Schemas and argument parsing share the same allow-list. A client can supply
    // values, never command names, option names or filesystem paths.
    sealed record Field(string Name, bool Required, bool Positional, long? Min, long Max, string[]? Choices = null)
    {
        public object Schema => Name == "via"
            ? new { type = "array", maxItems = GridRoute.Limit, items = new {
                type = "array", minItems = 2, maxItems = 2,
                items = new { type = "integer", minimum = int.MinValue, maximum = int.MaxValue } } }
            : Min.HasValue
            ? new { type = "integer", minimum = Min.Value, maximum = Max }
            : Choices != null ? new { type = "string", @enum = Choices }
            : Name == "entity" ? new { type = "string", minLength = 1, maxLength = Max, pattern = "^[a-zA-Z0-9_][a-zA-Z0-9_-]*([.][a-zA-Z0-9_][a-zA-Z0-9_-]*)*$" }
            : new { type = "string", minLength = 1, maxLength = Max, pattern = "^[a-zA-Z0-9_][a-zA-Z0-9_-]*$" };

        public string Read(JsonElement value)
        {
            if (Name == "via")
            {
                GridRoute.Read(value);
                return value.GetRawText();
            }
            if (Min.HasValue)
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long n) || n < Min || n > Max)
                    throw new ArgumentException($"{Name} must be an integer from {Min} to {Max}");
                return n.ToString(CultureInfo.InvariantCulture);
            }
            if (Name == "entity" && value.ValueKind == JsonValueKind.String && value.GetString() is string entity && entity.Length <= Max &&
              entity.Split('.').All(part => part.Length > 0 && part[0] != '-' && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) return entity;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } s ||
                s.Length > Max || s[0] == '-' || !s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                (Choices != null && !Choices.Contains(s)))
                throw new ArgumentException($"Invalid {Name}");
            return s;
        }
    }

    static Field Token(string name, bool required = false, bool positional = false, int length = 96) =>
        new(name, required, positional, null, length);
    static Field Number(string name, long min = 0, long max = MaxTick, bool required = false, bool positional = false) =>
        new(name, required, positional, min, max);
    static readonly Field Branch = Token("branch");

    sealed record Tool(string Name, string Description, string[] Command, params Field[] Fields)
    {
        public object Schema => new
        {
            name = Name,
            description = Description,
            inputSchema = new
            {
                type = "object",
                properties = Fields.ToDictionary(f => f.Name, f => f.Schema),
                required = Fields.Where(f => f.Required).Select(f => f.Name).ToArray(),
                additionalProperties = false
            }
        };

        public string[] Arguments(JsonElement args, IReadOnlyList<ActionSpec> specs)
        {
            if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected an arguments object");
            foreach (var p in args.EnumerateObject())
                if (!Fields.Any(f => f.Name == p.Name)) throw new ArgumentException($"Unknown argument: {p.Name}");

            List<string> result = [.. Command];
            foreach (var f in Fields)
            {
                if (args.TryGetProperty(f.Name, out var value))
                {
                    if (!f.Positional) result.Add("--" + f.Name);
                    result.Add(f.Read(value));
                }
                else if (f.Required) throw new ArgumentException($"Missing argument: {f.Name}");
            }
            bool Has(string field) => args.TryGetProperty(field, out _);
            if (Has("point") && Has("tick")) throw new ArgumentException("Use point or tick, not both");
            if (Name == "forge_command")
            {
                var spec = specs.Single(s => s.Id == args.GetProperty("action").GetString());
                if (Has("via") != spec.TakesPath)
                    throw new ArgumentException(spec.TakesPath ? "Expected via waypoints" : "Action takes no path");
                bool move = spec.TakesCell;
                if (Has("x") != move || Has("z") != move)
                    throw new ArgumentException(move ? "Expected x and z" : "Action takes no coordinates");
            }
            if (Name is "forge_capture" or "forge_capture_ui")
            {
                int w = Has("width") ? args.GetProperty("width").GetInt32() : 1920;
                int h = Has("height") ? args.GetProperty("height").GetInt32() : 1080;
                if ((long)w * h > 12_000_000) throw new ArgumentException("Frame exceeds the renderer pixel limit");
            }
            return [.. result];
        }
    }

    readonly Tool[] Catalog =
    [
        new("forge_inspect_world", "Read world state, tick, branch, revision and hash.", ["inspect", "world"], Branch),
        new("forge_inspect_entity", "Inspect one entity by numeric ID.", ["inspect", "entity"],
            Number("id", 1, uint.MaxValue, true, true), Branch),
        new("forge_inspect_pixel", "Inspect a captured frame in top-left pixel coordinates.", ["inspect", "pixel"],
            Number("x", 0, 4095, true, true), Number("y", 0, 4095, true, true), Token("frame", true, false, 160), Branch),
        new("forge_inspect_region", "Count visible object and control pixels inside a captured rectangle. " +
            "Coordinates start at top left. Use point.x and point.y with forge_inspect_pixel. Limit is per list.",
            ["inspect", "region"], Number("x", 0, 4095, true, true), Number("y", 0, 4095, true, true),
            Number("width", 1, 4096, true, true), Number("height", 1, 4096, true, true),
            Token("frame", true, false, 160), Number("limit", 1, 256), Branch),
        new("forge_capture", "Capture a frame for pixel inspection. Use layers=all on 3D color for exact normals and HDR lighting.", ["capture"],
            new Field("layers", false, false, null, 3, ["all"]),
            Number("width", 16, 4096), Number("height", 16, 4096),
            new Field("shading", false, false, null, 8, ["forward","deferred"]),
            new Field("view", false, false, null, 7, StudioDesign.Views),
            new Field("bloom", false, false, null, 3, ["on","off"]), Branch),
#if WINDOWS
        new("forge_capture_ui", "Inspect an offscreen game screen including controls.", ["capture","--ui"],
            new Field("layers", false, false, null, 3, ["all"]),
            Number("width",960,4096), Number("height",540,2160), Branch),
#endif
        new("forge_design","Read the active project revision, light, navigation, locale and focus order.",["design"]),
        new("forge_compare","Compare two branches without switching, including next differing inputs.",["compare"],
            Token("left",true,true),Token("right",true,true)),
        new("forge_simulate", "Advance this branch by a fixed number of ticks.", ["simulate"], Number("ticks", 1, MaxTick, true), Branch),
        new("forge_command", "Submit a game action. Optional id deduplicates, expected checks revision, at schedules a tick. " +
            string.Join(", ", actions.Select(a => a.Id + (a.TakesCell ? "(x,z)" : a.TakesPath ? "(via [[x,z],...])" : "") + " = " + a.Title)), ["command"],
            new Field("action", true, true, null, 96, actions.Select(a => a.Id).ToArray()),
            Number("x", int.MinValue, int.MaxValue), Number("z", int.MinValue, int.MaxValue),
            new Field("via", false, false, null, GridRoute.Limit),
            Number("expected", 0, 9_007_199_254_740_991), Token("id"), Number("at"), Branch),
        new("forge_snapshot", "Save a named snapshot of the current simulation.", ["snapshot"], Token("name", true, true), Branch),
        new("forge_fork", "Create and select a new branch at a snapshot point or tick. Omit both to use the head.", ["fork"],
            Token("name", true, true), Token("point"), Number("tick"), Branch),
        new("forge_branches", "List branches and their snapshots.", ["branches"], Branch),
        new("forge_switch", "Select an existing branch.", ["switch"], Token("name", true, true)),
        new("forge_replay", "Replay the branch up to the requested tick.", ["replay"], Number("tick"), Branch),
        new("forge_context", "Find entity context. Optional code is the one-based declaration number. Start at 1 for the active source excerpt and list of locations.", ["context"], Token("entity", true, true), Number("code",1,int.MaxValue), Branch)
    ];

    static string RequiredString(JsonElement p, string key) =>
        p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()! : throw new ArgumentException($"Missing or invalid {key}");

    object Call(JsonElement p, Func<string[], object> execute)
    {
        string name = RequiredString(p, "name");
        var tool = Catalog.FirstOrDefault(t => t.Name == name) ?? throw new ArgumentException("Unknown Forge tool");
        var args = tool.Arguments(p.TryGetProperty("arguments", out var a) ? a : Empty, actions);
        try
        {
            var value = execute(args);
            var structured = JsonSerializer.SerializeToElement(value, Wire.Json);
            return new
            {
                resultType = "complete",
                isError = false,
                content = new[] { new { type = "text", text = structured.GetRawText() } },
                structuredContent = structured.ValueKind == JsonValueKind.Object ? (object)structured : new { value = structured }
            };
        }
        catch (Exception ex)
        {
            return new { resultType = "complete", isError = true, content = new[] { new { type = "text", text = ex.Message } } };
        }
    }

    static object Fault(object? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };

    object? Handle(string line, Func<string[], object> execute, ref bool initialized)
    {
        using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var request = doc.RootElement;
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("jsonrpc", out var rpc) ||
            rpc.ValueKind != JsonValueKind.String || rpc.GetString() != "2.0" ||
            !request.TryGetProperty("method", out var op) || op.ValueKind != JsonValueKind.String)
            return Fault(null, -32600, "Invalid JSON-RPC request");

        // Notifications, including notifications/initialized, never execute a command.
        if (!request.TryGetProperty("id", out var incoming)) return null;
        if (incoming.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            return Fault(null, -32600, "Expected string or numeric request id");
        var id = incoming.Clone();
        var p = request.TryGetProperty("params", out var value) ? value : Empty;
        if (p.ValueKind != JsonValueKind.Object) return Fault(id, -32602, "Expected params object");
        object Reply(object result) => new { jsonrpc = "2.0", id, result };

        try
        {
            string? method = op.GetString();
            string? protocol = null;
            if (p.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty(Prefix + "protocolVersion", out _))
                protocol = RequiredString(meta, Prefix + "protocolVersion");
            if (protocol != null && protocol != Current)
                return new
                {
                    jsonrpc = "2.0",
                    id,
                    error = new
                    {
                        code = -32022,
                        message = "Unsupported protocol version",
                        data = new { supported = Versions, requested = protocol }
                    }
                };
            switch (method)
            {
                case "initialize":
                    string requested = RequiredString(p, "protocolVersion");
                    initialized = true;
                    return Reply(new
                    {
                        protocolVersion = Legacy.Contains(requested) ? requested : Legacy[0],
                        capabilities = Capabilities,
                        serverInfo = Server
                    });
                case "server/discover":
                    return Reply(new
                    {
                        resultType = "complete",
                        supportedVersions = Versions,
                        capabilities = Capabilities,
                        _meta = new Dictionary<string, object> { [Prefix + "serverInfo"] = Server }
                    });
                case "ping":
                    return Reply(new { resultType = "complete" });
                case "tools/list":
                case "tools/call":
                    if (!initialized && protocol == null)
                        return Fault(id, -32600, "Initialize first or provide protocol metadata");
                    if (method == "tools/call") return Reply(Call(p, execute));
                    return Reply(new { resultType = "complete", tools = Catalog.Select(t => t.Schema).ToArray() });
                default:
                    return Fault(id, -32601, "Method not found");
            }
        }
        catch (ArgumentException ex) { return Fault(id, -32602, ex.Message); }
    }

    public int Run(Func<string[], object> execute)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        bool initialized = false;
        while (Console.ReadLine() is { } line)
        {
            object? response;
            try
            {
                response = line.Length > 65536 ? Fault(null, -32600, "Request too large") : Handle(line, execute, ref initialized);
            }
            catch (JsonException) { response = Fault(null, -32700, "Parse error"); }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                response = Fault(null, -32603, "Internal error");
            }
            if (response != null)
            {
                Console.WriteLine(Wire.Text(response));
                Console.Out.Flush();
            }
        }
        return 0;
    }
}
